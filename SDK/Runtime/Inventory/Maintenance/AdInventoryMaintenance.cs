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
        private readonly AdPreloader _loader; // 共享的实际发单入口.
        private readonly IScheduler _scheduler; // 缺省时仅手动备货.
        private readonly Func<AdFormat, string, bool> _isReady; // 平台就绪查询.
        private readonly Func<AdTier, bool> _onFailure; // 开启退档时向流程报告目标失败.
        private AdTier? _originalTarget; // 首次选档, 不随梯度降低而变化.
        private double? _predictedEcpm; // 梯度请求使用的原始预测价.
        private AdUnitInventory _baseline; // 已启动维护的基准单元.
        private AdUnitInventory _target; // 最近维护的非基准单元.
        private AdTier? _tier; // 本轮需要的目标, 等待预测时为空.
        private AdDecisionOrigin _origin; // 当前备货需求的来源, 已有库存仍保留原始发单来源.
        private bool? _reported; // 过滤同一目标重复的可用性通知.

        /// <summary>绑定同一格式共用的加载与维护能力.</summary>
        /// <param name="loader">实际发单入口.</param>
        /// <param name="isReady">平台实时查询.</param>
        /// <param name="scheduler">可选调度器.</param>
        /// <param name="onFailure">需要切换梯度时的失败通知, 为空时按同档退避.</param>
        internal AdInventoryMaintenance(AdPreloader loader, Func<AdFormat, string, bool> isReady,
            IScheduler scheduler, Func<AdTier, bool> onFailure)
        {
            this._loader = loader;
            this._isReady = isReady ?? throw new ArgumentNullException(nameof(isReady));
            this._scheduler = scheduler;
            this._onFailure = onFailure;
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

            // 相同单元保留已开始的退避, 已退出的单元仅保留缓存.
            if (this._target.AdUnitId == id)
                this._target.Retry.BeginRound();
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
            Cancel(ref this._target);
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
                this._target = unit;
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

            // 上探的梯度只接受首发入口. 常规补货、手动预加载和延迟重试都不能再次请求 H.
            if (tier != AdTier.Base && this._origin?.IsProbe == true && (commit == null || !unit.CanRequest))
                return false;
            if (unit.State == AdUnitInventoryState.Ready)
            {
                if (!unit.Expiration.Pending && this._scheduler != null)
                    Review(unit, tier);
                else
                    Report(unit, tier, true, unit.LoadContext);
                return false;
            }

            // 已禁用的单元不向平台重复发单, 启用退档时允许继续选择较低档位.
            if (unit.Retry.Disabled)
            {
                Report(unit, tier, false, null);
                if (tier != AdTier.Base && Needs(unit, tier))
                    return this._onFailure?.Invoke(tier) == true;
                return false;
            }
            if (unit.State != AdUnitInventoryState.Idle || unit.Retry.Blocked)
                return false;

            // 固定真实请求的来源, 后续换轮不会修改该请求的归属.
            if (tier == this._tier)
                this._reported = null;
            var plan = new AdLoadPlan(reason, this._origin, this._originalTarget, tier, parent,
                tier == AdTier.Base ? null : this._predictedEcpm);
            try
            {
                return this._loader.TryPreload(unit, plan, result => Complete(unit, tier, result), commit);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"单元加载中断, format={unit.Format}, id={unit.AdUnitId}, 继续检查其他库存. {exception}");
                return false;
            }
        }

        /// <summary>成功维护过期检查, 失败选择同档重试或通知流程切换目标.</summary>
        /// <param name="unit">已更新状态的单元.</param>
        /// <param name="tier">实际加载档位.</param>
        /// <param name="result">本次唯一终态.</param>
        private void Complete(AdUnitInventory unit, AdTier tier, AdLoadResult result)
        {
            if (!Needs(unit, tier))
                return;

            // 按原发单来源限制梯度失败的处理. 旧上探的迟到失败也不能降低新一轮的常规档位.
            if (!result.Success && tier != AdTier.Base && result.Source.Origin?.IsProbe == true)
            {
                Report(unit, tier, false, result.Source);
                return;
            }
            var lower = !result.Success && tier != AdTier.Base && this._onFailure != null;
            if (result.Success)
                ScheduleReview(unit, tier);
            else if (!lower && result.CanRetry && this._scheduler != null)
                unit.Retry.Schedule(this._scheduler, unit, tier == AdTier.Base, result.Source, this._loader.Events,
                    () => Request(unit, tier, AdLoadReason.Retry, result.Source));

            // 先记录失败单元, 再允许同步加载下一档.
            Report(unit, tier, result.Success, result.Source);
            if (lower && Needs(unit, tier))
                this._onFailure(tier);
        }

        /// <summary>复核所有仍有需求的就绪库存.</summary>
        internal void ReviewInventory()
        {
            if (this._baseline != null)
                Review(this._baseline, AdTier.Base);
            if (this._target != null && this._tier.HasValue)
                Review(this._target, this._tier.Value);
        }

        /// <summary>为仍有需求的库存安排下一次复核.</summary>
        /// <param name="unit">已就绪单元.</param>
        /// <param name="tier">对应档位.</param>
        private void ScheduleReview(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler != null && unit.State == AdUnitInventoryState.Ready && Needs(unit, tier))
                unit.Expiration.Schedule(this._scheduler, unit, () => Review(unit, tier));
        }

        /// <summary>查询异常时保留库存并继续定时检查.</summary>
        /// <param name="unit">原库存单元.</param>
        /// <param name="tier">对应档位.</param>
        private void Review(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler == null || !Needs(unit, tier) || unit.State != AdUnitInventoryState.Ready)
                return;
            var ready = Check(unit, tier);
            ScheduleReview(unit, tier);
            if (ready == AdReadiness.Ready)
                Report(unit, tier, true, unit.LoadContext);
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
                if (source != null && Needs(unit, tier))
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
            if (tier != AdTier.Base && this._origin?.IsProbe == true)
                return;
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
