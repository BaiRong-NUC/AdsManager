using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Inventory.Maintenance
{
    /// <summary>按流程层声明的单元需求复核库存, 重试和补货均在库存内完成.</summary>
    internal sealed class AdInventoryMaintenance
    {
        private const int MaxGradientRequests = 2; // 每个格式每轮最多发两笔非基准请求, 包含重试和补货.
        private readonly AdPreloader _loader; // 共享的实际发单入口.
        private readonly IScheduler _scheduler; // 缺省时仅手动备货.
        private readonly Func<AdFormat, string, bool> _isReady; // 平台就绪查询.
        private readonly Action<AdTier> _onFailure; // 梯度明确失败后由流程决定下一档.
        private readonly bool _lowerOnFailure; // 常规轮是否改用相邻低档, 上探轮独立执行恢复策略.
        private AdTier? _originalTarget; // 首次选档, 不随梯度降低而变化.
        private double? _predictedEcpm; // 梯度请求使用的原始预测价.
        private AdUnitInventory _baseline; // 已启动维护的基准单元.
        private AdUnitInventory _target; // 本轮希望加载的非基准单元, 可以被上一轮库存暂时阻挡.
        private AdLoadReason _targetReason; // 首次提出当前需求的原因, 跨轮等待结束后沿用.
        private AdUnitInventory _gradient; // 当前实际在途、就绪或占用的梯度, 换轮不丢弃.
        private bool _loadingGradient; // 从真实取得发单权到终态事件分发结束, 防止同步重入发出另一档.
        private int _round; // 独立于采集开关的决策轮次, 隔离旧请求和新需求.
        private int _gradientRequests; // 当前轮已取得加载权的梯度请求数.
        private AdTier? _tier; // 本轮需要的目标, 等待预测时为空.
        private AdDecisionOrigin _origin; // 当前备货需求的来源, 已有库存仍保留原始发单来源.
        private bool? _reported; // 过滤同一目标重复的可用性通知.
        internal bool CanLoadGradient => this._gradientRequests < MaxGradientRequests; // 本轮剩余发单资格.
        internal AdTier? ActiveTier => this._gradient?.LoadContext?.ActualTier; // 释放库存时加载来源同步清空.
        internal bool HasGradient => this._loadingGradient || ActiveTier.HasValue; // 未消费的旧库存也会阻止新梯度.

        /// <summary>绑定同一格式共用的加载与维护能力.</summary>
        /// <param name="loader">实际发单入口.</param>
        /// <param name="isReady">平台实时查询.</param>
        /// <param name="scheduler">可选调度器.</param>
        /// <param name="onFailure">需要切换梯度时的失败通知.</param>
        /// <param name="lowerOnFailure">常规首档失败后是否尝试相邻低档.</param>
        internal AdInventoryMaintenance(AdPreloader loader, Func<AdFormat, string, bool> isReady,
            IScheduler scheduler, Action<AdTier> onFailure, bool lowerOnFailure)
        {
            this._loader = loader;
            this._isReady = isReady ?? throw new ArgumentNullException(nameof(isReady));
            this._scheduler = scheduler;
            this._onFailure = onFailure;
            this._lowerOnFailure = lowerOnFailure;
        }

        /// <summary>正式采用新决策时重置次数, 保留平台仍在处理的请求与已缓存梯度.</summary>
        internal void BeginRound()
        {
            this._round++;
            this._gradientRequests = 0;
        }

        /// <summary>换轮时暂停旧目标, 确认换档才撤销原单元的等待.</summary>
        /// <param name="tier">本轮目标.</param>
        /// <param name="id">已映射的单元 ID.</param>
        /// <param name="origin">本轮决策来源.</param>
        /// <param name="originalTarget">首次选档.</param>
        /// <param name="predictedEcpm">本轮预测价.</param>
        internal void SetTarget(AdTier? tier, string id, AdDecisionOrigin origin, AdTier? originalTarget, double? predictedEcpm)
        {
            this._originalTarget = originalTarget;
            this._predictedEcpm = predictedEcpm;
            this._tier = tier;
            this._origin = origin;
            this._reported = null;
            if (!tier.HasValue || this._target == null)
                return;

            // 同档保留原退避截止时间. 换档时旧梯度仍可在后续展示使用, 继续复核其有效性.
            if (this._target.AdUnitId == id)
                this._target.Retry.BeginRound();
            else if (this._target == this._gradient && HasGradient)
                this._target = null;
            else
                Cancel(ref this._target);
        }

        /// <summary>先解除单元需求, 再取消可能同步通知接收器的任务.</summary>
        /// <param name="unit">待解除维护的单元.</param>
        private static void Cancel(ref AdUnitInventory unit)
        {
            var previous = unit;
            unit = null;
            previous?.Expiration.Cancel();
            previous?.Retry.Reset();
        }

        /// <summary>退出后在途结果不能重新建立任务.</summary>
        internal void Stop()
        {
            this._tier = null;
            Cancel(ref this._baseline);
            if (this._gradient != this._target)
                Cancel(ref this._gradient);
            Cancel(ref this._target);
            this._gradient = null;
        }

        /// <summary>绑定单元并检查是否需要真实发单.</summary>
        /// <param name="unit">本次需要的库存.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">备货原因.</param>
        /// <param name="commit">仅首次发出上探梯度时提供的登记方法.</param>
        /// <returns>是否实际发单.</returns>
        internal bool Ensure(AdUnitInventory unit, AdTier tier, AdLoadReason reason, Func<long, bool> commit = null)
        {
            if (tier == AdTier.Base)
                this._baseline = unit;
            else if (tier == this._tier)
            {
                // 手动预加载重入时保留先前已登记的换轮原因.
                if (this._target != unit || reason != AdLoadReason.Preload)
                    this._targetReason = reason;
                this._target = unit;
            }
            else
                return false;
            return Request(unit, tier, reason, commit: commit);
        }

        /// <summary>延迟回调执行时核对单元和档位是否仍在维护.</summary>
        /// <param name="unit">原库存单元.</param>
        /// <param name="tier">原档位.</param>
        /// <returns>当前是否仍有需求.</returns>
        private bool Needs(AdUnitInventory unit, AdTier tier) => tier == AdTier.Base
            ? unit == this._baseline : tier == this._tier && unit == this._target;

        /// <summary>主动加载和自动补货共享库存、禁用和退避检查.</summary>
        /// <param name="unit">待加载的单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">请求原因.</param>
        /// <param name="parent">重试的父请求.</param>
        /// <param name="commit">真实发单前的策略登记, 常规请求为空.</param>
        /// <returns>是否发起新的平台请求.</returns>
        private bool Request(AdUnitInventory unit, AdTier tier, AdLoadReason reason, AdLoadContext parent = null,
            Func<long, bool> commit = null)
        {
            if (!Needs(unit, tier))
                return false;

            // 同格式只保留一份梯度. 已有库存等待展示, 在途请求等待明确终态, 基准独立补货.
            if (tier != AdTier.Base)
            {
                if (this._loadingGradient || (HasGradient && this._gradient != unit))
                    return false;
                if (this._origin?.IsProbe == true && (!unit.CanRequest || (commit == null && reason != AdLoadReason.ProbeNormal)))
                    return false;
            }
            if (unit.State == AdUnitInventoryState.Ready)
            {
                if (!unit.Expiration.Pending && this._scheduler != null)
                    Review(unit, tier);
                else
                    Report(unit, tier, true, unit.LoadContext);
                return false;
            }

            // 已禁用的单元只报告不可用. 未发单或仍在退避时没有本轮失败终态, 不能借此跳档.
            if (unit.Retry.Disabled)
            {
                Report(unit, tier, false, null);
                return false;
            }
            if (unit.State != AdUnitInventoryState.Idle || unit.Retry.Blocked || (tier != AdTier.Base && !CanLoadGradient))
                return false;

            // 固定真实请求的来源, 后续换轮不会修改该请求的归属.
            if (tier == this._tier)
                this._reported = null;
            var plan = new AdLoadPlan(reason, this._origin, this._originalTarget, tier, parent,
                tier == AdTier.Base ? null : this._predictedEcpm);
            var round = this._round;
            Func<long, bool> register = null;
            if (tier != AdTier.Base)
                register = now => CommitGradient(unit, tier, round, now, commit);
            try
            {
                return this._loader.TryPreload(unit, plan, result => Complete(unit, tier, round, result), register);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"单元加载中断, format={unit.Format}, id={unit.AdUnitId}, 继续检查其他库存. {exception}");
                return false;
            }
        }

        /// <summary>取得单元加载权后、对外通知前锁定本格式, 只有真实发单才消耗本轮次数.</summary>
        /// <param name="unit">准备发出的梯度单元.</param>
        /// <param name="tier">实际梯度.</param>
        /// <param name="round">提出需求时的轮次.</param>
        /// <param name="now">与请求点位一致的发单时间.</param>
        /// <param name="commit">仅高档首次上探时登记频控.</param>
        /// <returns>允许平台执行本次加载时为真.</returns>
        private bool CommitGradient(AdUnitInventory unit, AdTier tier, int round, long now, Func<long, bool> commit)
        {
            if (round != this._round || !Needs(unit, tier) || !CanLoadGradient || HasGradient)
                return false;

            // 登记可能调用本地存档或调度器. 被拒绝或抛错时归还发单权, 由加载入口撤销单元占用.
            this._loadingGradient = true;
            var accepted = false;
            try
            {
                accepted = commit == null || commit(now);
                if (accepted)
                {
                    this._gradient = unit;
                    this._gradientRequests++;
                }
                return accepted;
            }
            finally
            {
                this._loadingGradient = accepted;
            }
        }

        /// <summary>成功维护过期检查, 失败选择同档重试或通知流程切换目标.</summary>
        /// <param name="unit">已更新状态的单元.</param>
        /// <param name="tier">实际加载档位.</param>
        /// <param name="round">真实发单时的决策轮次.</param>
        /// <param name="result">本次唯一终态.</param>
        private void Complete(AdUnitInventory unit, AdTier tier, int round, AdLoadResult result)
        {
            // 旧梯度成功时继续复核原库存. 仅当前轮真实失败才可退档, 旧失败不能跳过新一轮首档.
            var gradient = tier != AdTier.Base;
            var lower = gradient && (this._lowerOnFailure || result.Source.Origin?.IsProbe == true);
            if (result.Success)
                ScheduleReview(unit, tier);
            // 回调可能同步展示并消耗库存. 新轮只有在仍持有原批次时才能复用它的成功反馈.
            var reusable = result.Success && unit.LoadContext == result.Source;
            if (Needs(unit, tier) && (!gradient || round == this._round || reusable))
            {
                if (!result.Success && !lower && result.CanRetry && this._scheduler != null)
                    unit.Retry.Schedule(this._scheduler, unit, !gradient || CanLoadGradient, result.Source, this._loader.Events,
                        () => Request(unit, tier, AdLoadReason.Retry, result.Source));
                Report(unit, tier, result.Success, result.Source);
            }
            if (!gradient)
                return;

            // 终态事件可能同步触发手动备货或 Base 关闭. 释放在途标记后只执行最新需求.
            this._loadingGradient = false;
            if (round != this._round)
            {
                if (!HasGradient && this._target != null && this._tier > AdTier.Base)
                    Request(this._target, this._tier.Value, this._targetReason);
                return;
            }
            if (!result.Success && lower && Needs(unit, tier))
                this._onFailure(tier);
        }

        /// <summary>复核所有仍有需求的就绪库存.</summary>
        internal void ReviewInventory()
        {
            if (this._baseline != null)
                Review(this._baseline, AdTier.Base);
            if (ActiveTier is { } active)
                Review(this._gradient, active);
            else if (this._target != null && this._tier.HasValue)
                Review(this._target, this._tier.Value);
        }

        /// <summary>实际保留的上轮梯度与当前目标都需要在展示前确认有效.</summary>
        /// <param name="unit">持有库存的单元.</param>
        /// <param name="tier">该库存的实际档位.</param>
        /// <returns>当前流程需要维护该库存时为真.</returns>
        private bool Maintains(AdUnitInventory unit, AdTier tier) => unit == this._gradient || Needs(unit, tier);

        /// <summary>为仍有需求的库存安排下一次复核.</summary>
        /// <param name="unit">已就绪单元.</param>
        /// <param name="tier">对应档位.</param>
        private void ScheduleReview(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler != null && unit.State == AdUnitInventoryState.Ready && Maintains(unit, tier))
                unit.Expiration.Schedule(this._scheduler, unit, () => Review(unit, tier));
        }

        /// <summary>查询异常时保留库存并继续定时检查.</summary>
        /// <param name="unit">原库存单元.</param>
        /// <param name="tier">对应档位.</param>
        private void Review(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler == null || !Maintains(unit, tier) || unit.State != AdUnitInventoryState.Ready)
                return;
            var ready = Check(unit, tier);
            ScheduleReview(unit, tier);
            if (ready == AdReadiness.Ready)
                Report(unit, tier, true, unit.LoadContext);
        }

        /// <summary>只读复核已有的真实梯度和基准. 跨轮复用的梯度可能与当前预测目标不同.</summary>
        /// <returns>任一份库存同时得到本地和平台确认时为真.</returns>
        internal bool HasReadyInventory()
        {
            // 预览只需找到一份可用库存. 留到提交时才按当时估值决定顺序和处理失效.
            if (this._gradient?.Expiration.Check(this._gradient, this._isReady, null) == AdReadiness.Ready)
                return true;

            // 梯度在途、过期或查询异常时, 独立检查可垫播的 Base.
            return this._baseline?.Expiration.Check(this._baseline, this._isReady, null) == AdReadiness.Ready;
        }

        /// <summary>展示前仅复核指定单元, 占用顺序由流程层决定.</summary>
        /// <param name="unit">候选库存.</param>
        /// <param name="tier">候选档位.</param>
        /// <returns>实际取得占用权时返回 Ready, 否则保留本次复核结果.</returns>
        internal AdReadiness Reserve(AdUnitInventory unit, AdTier tier)
        {
            var readiness = Check(unit, tier);
            if (readiness != AdReadiness.Ready)
                return readiness;

            // 复核期间库存可能已被占用, 只有最终占用成功才向流程报告可用.
            if (!unit.TryReserve())
                return AdReadiness.NotReady;
            Report(unit, tier, true, unit.LoadContext);
            return AdReadiness.Ready;
        }

        /// <summary>复核和展示共享相同的失效处理.</summary>
        /// <param name="unit">待检查单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <returns>本地状态或平台复核结果.</returns>
        private AdReadiness Check(AdUnitInventory unit, AdTier tier)
        {
            return unit.Expiration.Check(unit, this._isReady, source =>
            {
                if (source != null && Maintains(unit, tier))
                    this._loader.Events?.InventoryExpired(source, this._origin, this._originalTarget);
                ScheduleRefill(unit, tier, AdLoadReason.Expired);
            });
        }

        /// <summary>过期和展示失败后异步补货, 到期再次检查需求.</summary>
        /// <param name="unit">已释放的单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">补货原因.</param>
        internal void ScheduleRefill(AdUnitInventory unit, AdTier tier, AdLoadReason reason)
        {
            if (tier != AdTier.Base)
            {
                if (this._origin?.IsProbe == true || !CanLoadGradient)
                    return;

                // 上一轮库存过期或展示失败时, 改为补当前尚未发出的需求, 不能复活旧高档.
                if (unit == this._gradient && this._target != null && this._tier > AdTier.Base)
                {
                    unit = this._target;
                    tier = this._tier.Value;
                }
            }
            if (this._scheduler == null || !Needs(unit, tier) || unit.State != AdUnitInventoryState.Idle || unit.Retry.Blocked)
                return;
            if (tier == this._tier)
                this._reported = null;
            unit.Expiration.Schedule(this._scheduler, unit, () => Request(unit, tier, reason));
        }

        /// <summary>仅复核已缓存基准, 不占用库存. 平台明确拒绝时沿用正常失效处理.</summary>
        /// <returns>本次基准就绪检查结果.</returns>
        internal AdReadiness CheckBase() => this._baseline == null ? AdReadiness.NotReady : Check(this._baseline, AdTier.Base);

        /// <summary>只记录本轮目标的可用性变化.</summary>
        /// <param name="unit">实际单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="available">当前可用性.</param>
        /// <param name="source">库存的原请求.</param>
        private void Report(AdUnitInventory unit, AdTier tier, bool available, AdLoadContext source)
        {
            if (tier != this._originalTarget || tier != this._tier || this._reported == available)
                return;
            this._reported = available;
            this._loader.Events?.Decision(unit.Format, this._origin, tier, available, source);
        }
    }
}
