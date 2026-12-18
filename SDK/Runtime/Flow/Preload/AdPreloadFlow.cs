using System;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Inventory.Maintenance;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Flow.Preload
{
    /// <summary>当前选择的实际结果, 供会话和采集共同使用.</summary>
    internal struct AdReservation
    {
        internal AdUnitInventory Unit; // 已占用单元, 无库存时为空.
        internal AdTier Actual; // 成功占用时的档位.
        internal bool? TargetReady; // 原目标状态, 未查或查询异常时为空.
        internal bool? BaseReady; // 基准状态, 未查或查询异常时为空.
        internal string FallbackReason; // 原目标是梯度且占用基准时的兜底原因.
    }

    /// <summary>协调单格式的选档时机、备货顺序和展示兜底.</summary>
    public sealed class AdPreloadFlow
    {
        private readonly AdInventory _inventory; // 各格式共享的单元库存.
        private readonly AdDecision _decision; // 当前格式的价格预测和单元选择.
        private readonly AdInventoryMaintenance _maintenance; // 当前格式独立的维护任务.
        private bool _ready; // 宿主已允许发单.
        private bool _stopped; // 退出后停止备货.
        private string _lastOpportunityDecisionId; // 最近进入选库存阶段的决策, 同轮退档或回调重入时只标记一次.
        private AdLoadReason _reason; // 异步预测完成后沿用的备货原因.
        internal AdFormat Format { get; } // 当前广告格式.
        internal string BaseId { get; } // 常备的基准单元.
        private AdTier? Target => this._decision.Target; // 实际尝试的目标档位.
        internal AdTier? OriginalTarget => this._decision.OriginalTarget; // 本轮展示归因的原始目标.
        internal AdDecisionOrigin Origin => this._decision.Origin; // 请求时可见的地区、版本和决策标识.

        /// <summary>建立单格式流程, 首轮预测可以早于平台就绪.</summary>
        /// <param name="loader">共享加载入口.</param>
        /// <param name="units">本格式单元与价格分界.</param>
        /// <param name="isReady">平台实时库存查询.</param>
        /// <param name="model">可选价格预测函数.</param>
        /// <param name="scheduler">宿主调度器.</param>
        /// <param name="config">可选宿主输入、特征历史和退档开关.</param>
        public AdPreloadFlow(AdPreloader loader, AdUnitConfig units, Func<AdFormat, string, bool> isReady,
            AdTierModel model = null, IScheduler scheduler = null, AdFlowConfig config = null)
        {
            if (units == null)
                throw new ArgumentNullException(nameof(units));
            this._inventory = loader?.Inventory ?? throw new ArgumentNullException(nameof(loader));
            Format = units.Format;
            BaseId = units.UnitId(AdTier.Base);

            // 先完成组装, 同步预测也能立即登记目标.
            this._maintenance = new AdInventoryMaintenance(loader, isReady, scheduler,
                config?.LowerOnLoadFailure == true ? Lower : (Func<AdTier, bool>)null);
            this._decision = new AdDecision(units, model, config?.Statistics, config?.ModelContext, loader.Events, ApplyTarget);
            this._decision.Advance();
        }

        /// <summary>仅首次就绪时自动备货.</summary>
        internal void PreloadOnStartup()
        {
            if (!this._ready)
                Prepare(AdLoadReason.Startup);
        }

        /// <summary>检查基准和当前目标的库存缺口.</summary>
        /// <returns>是否真实发单.</returns>
        public bool TryPreload() => Prepare(AdLoadReason.Preload);

        /// <summary>先保基准, 再尝试当前价格单元.</summary>
        /// <param name="reason">备货原因.</param>
        /// <returns>任一库存发单时为真.</returns>
        private bool Prepare(AdLoadReason reason)
        {
            if (this._stopped)
                return false;
            this._ready = true;
            this._reason = reason;
            // 异步预测尚未正式采用时, 先发出的基准也应保留本轮已读取的地区与版本.
            if (!Target.HasValue)
                UpdateDemand();
            var requested = this._maintenance.Ensure(this._inventory.GetOrCreate(Format, BaseId), AdTier.Base, reason);
            return PrepareTarget(reason) || requested;
        }

        /// <summary>预测未返回或已退至基准时不重复请求.</summary>
        /// <param name="reason">备货原因.</param>
        /// <returns>目标是否发单.</returns>
        private bool PrepareTarget(AdLoadReason reason)
        {
            if (this._stopped || !Target.HasValue || Target == AdTier.Base)
                return false;
            var unit = this._inventory.GetOrCreate(Format, this._decision.TargetId);
            return this._maintenance.Ensure(unit, Target.Value, reason);
        }

        /// <summary>采用预测结果, 平台未就绪时仅更新需求.</summary>
        private void ApplyTarget()
        {
            UpdateDemand();
            if (this._ready)
                Prepare(this._reason);
        }

        /// <summary>同轮只降低价格单元, 基准的退避和在途请求保持不变.</summary>
        /// <param name="failed">实际失败的档位.</param>
        /// <returns>下一档是否发起真实加载.</returns>
        private bool Lower(AdTier failed)
        {
            if (this._stopped || !this._decision.TryLower(failed))
                return false;
            UpdateDemand();
            return PrepareTarget(AdLoadReason.LowerTier);
        }

        /// <summary>同步当前备货需求, 保留首次预测供加载事件归因.</summary>
        private void UpdateDemand() => this._maintenance.SetTarget(Target, this._decision.TargetId,
            Origin, OriginalTarget, this._decision.PredictedEcpm);

        /// <summary>按目标优先、基准兜底申请展示, 查询时不创建库存.</summary>
        /// <param name="unit">成功占用的库存, 缺货时为空.</param>
        /// <returns>本次是否取得占用权.</returns>
        public bool TryReserveForShow(out AdUnitInventory unit)
        {
            unit = ReserveForShow().Unit;
            return unit != null;
        }

        /// <summary>只在通过格式和全屏互斥检查后登记业务机会, 无库存也消耗本轮首次标记.</summary>
        /// <returns>是否首次进入选库存, 未正式采用决策时为空.</returns>
        internal bool? BeginOpportunity()
        {
            if (Origin?.Id == null)
                return null;
            var first = this._lastOpportunityDecisionId != Origin.Id;
            this._lastOpportunityDecisionId = Origin.Id;
            return first;
        }

        /// <summary>先尝试当前梯度, 失败后只复核一次基准.</summary>
        /// <returns>占用结果和实际观察到的就绪状态.</returns>
        internal AdReservation ReserveForShow()
        {
            var result = new AdReservation();
            if (this._stopped)
                return result;

            // 因加载失败退档后只保留原原因, 不把当前梯度的复核结果当成原目标的就绪状态.
            var original = OriginalTarget;
            var current = Target;
            var unavailable = AdReadiness.LoadFailed;
            if (current.HasValue && current != AdTier.Base)
            {
                var status = Reserve(this._decision.TargetId, current.Value, out var candidate);
                if (current == original)
                {
                    result.TargetReady = ReadyValue(status);
                    unavailable = status;
                }
                if (status == AdReadiness.Ready)
                {
                    result.Unit = candidate;
                    result.Actual = current.Value;
                    return result;
                }
            }

            // 原目标为基准时共用复核结果, 未取得库存时不产生兜底原因.
            var baselineStatus = Reserve(BaseId, AdTier.Base, out var baseline);
            result.BaseReady = ReadyValue(baselineStatus);
            if (original == AdTier.Base)
                result.TargetReady = result.BaseReady;
            if (baselineStatus == AdReadiness.Ready)
            {
                result.Unit = baseline;
                result.Actual = AdTier.Base;
                if (original > AdTier.Base)
                    result.FallbackReason = unavailable.ToString();
            }
            return result;
        }

        /// <summary>只查询已有单元, 无库存时不创建实例.</summary>
        /// <param name="id">候选单元 ID.</param>
        /// <param name="tier">该单元的实际档位.</param>
        /// <param name="unit">查到的单元, 仅 Ready 时已占用.</param>
        /// <returns>实际复核结果.</returns>
        private AdReadiness Reserve(string id, AdTier tier, out AdUnitInventory unit)
        {
            return this._inventory.TryGet(Format, id, out unit) ? this._maintenance.Reserve(unit, tier) : AdReadiness.NotReady;
        }

        /// <summary>平台查询异常时保留未知, 区别于明确失效.</summary>
        /// <param name="status">本次复核结果.</param>
        /// <returns>就绪、未就绪或未知.</returns>
        private static bool? ReadyValue(AdReadiness status)
        {
            return status == AdReadiness.ReadinessError ? (bool?)null : status == AdReadiness.Ready;
        }

        /// <summary>正常关闭启动下一轮, 展示失败只恢复实际消耗的单元.</summary>
        /// <param name="unit">会话刚释放的库存.</param>
        /// <param name="actual">实际占用档位.</param>
        /// <param name="closed">是否正常关闭.</param>
        internal void EndShow(AdUnitInventory unit, AdTier actual, bool closed)
        {
            if (this._stopped)
                return;
            if (!closed)
            {
                this._maintenance.ScheduleRefill(unit, actual, AdLoadReason.DisplayFailed);
                return;
            }

            // 异步等待期间先补基准, 过期的预测由决策层忽略.
            this._ready = true;
            this._reason = AdLoadReason.Closed;
            this._maintenance.SetTarget(null, null, null, null, null);
            this._decision.Advance();
            if (!Target.HasValue)
                Prepare(AdLoadReason.Closed);
        }

        /// <summary>宿主恢复前台后复核在维护的库存.</summary>
        internal void ReviewInventory() => this._maintenance.ReviewInventory();

        /// <summary>使在途预测失效并取消库存任务.</summary>
        internal void Stop()
        {
            this._stopped = true;
            this._decision.Stop();
            this._maintenance.Stop();
        }
    }
}
