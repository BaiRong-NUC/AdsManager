using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Inventory.Maintenance;
using LSFramework.Ads.Inventory.Reservation;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Routing
{
    /// <summary>映射基准与目标, 记录库存可用性, 不驱动额外推理.</summary>
    public sealed class AdPreloadRouter : IAdInventoryPolicy
    {
        private readonly AdPreloader _preloader; // 共享的真实加载入口.
        private readonly AdUnitRoute _route; // 当前格式的档位与单元映射.
        private AdUnitInventory _activeTarget; // 换档时退出维护的非基准单元.
        private bool _ready; // 是否允许异步目标发布后自动补货.
        private AdLoadReason _pendingReason; // 等待异步目标时保留的备货原因.
        private bool _stopped; // 退出后忽略迟到请求与结果.
        private bool? _reported; // 本轮已采集的库存可用性, 用于过滤重复复核.
        private AdDecision Decision { get; } // 当前格式独立的选档决策.
        internal AdInventoryMaintenance Maintenance { get; } // 库存复核与补货入口.
        internal AdTier? Target => Decision.Target; // 当前正式采用的目标档位.
        internal string BaseId => this._route.AdUnitIds[0]; // 基准单元 ID.
        AdTier? IAdInventoryPolicy.Target => Target; // 复核时采用的目标.
        internal string DecisionId => Decision.DecisionId; // 展示和库存共用的当前决策标识.
        string IAdInventoryPolicy.DecisionId => DecisionId; // 复核时采用的决策.

        /// <summary>按广告格式组装选档和维护入口, 平台就绪前只进行推理.</summary>
        /// <param name="preloader">共享的预加载器.</param>
        /// <param name="route">档位映射.</param>
        /// <param name="model">选档模型.</param>
        /// <param name="samples">宿主提供的设备与游戏输入.</param>
        /// <param name="scheduler">未提供时停用自动维护.</param>
        /// <param name="statistics">只传递给决策层的统计读取接口.</param>
        public AdPreloadRouter(AdPreloader preloader, AdUnitRoute route, AdTierModel model = null,
            IScheduler scheduler = null, IAdStatisticsReader statistics = null, Tracking.Samples.AdSampleSource samples = null)
        {
            this._preloader = preloader ?? throw new ArgumentNullException(nameof(preloader));
            this._route = route ?? throw new ArgumentNullException(nameof(route));

            // 预测可能同步发布结果, 先绑定全部依赖.
            Maintenance = new AdInventoryMaintenance(this, scheduler, preloader.Events);
            Decision = new AdDecision(route.Format, route.PriceBoundaries, model, statistics, samples,
                preloader.Events, OnTargetChanged);
            Decision.Advance();
        }

        /// <summary>将展示前和定时复核绑定到同一平台查询.</summary>
        /// <param name="isReady">平台就绪查询.</param>
        /// <returns>本格式的库存占用入口.</returns>
        public AdShowReservation CreateShowReservation(Func<AdFormat, string, bool> isReady)
        {
            var reservation = new AdShowReservation(this._preloader.Inventory, this._route, isReady, this);
            Maintenance.IsReady = isReady;
            return reservation;
        }

        /// <summary>首次就绪才开始备货.</summary>
        internal void PreloadOnStartup()
        {
            if (!this._ready)
                TryPreload(AdLoadReason.Startup);
        }

        /// <summary>按当前目标和基准准备库存.</summary>
        /// <returns>发出新请求时为 true.</returns>
        public bool TryPreload() => TryPreload(AdLoadReason.Preload);

        /// <summary>优先准备基准, 异步预测完成后再准备目标.</summary>
        /// <param name="reason">触发备货的原因.</param>
        /// <returns>至少一个单元发单时为 true.</returns>
        private bool TryPreload(AdLoadReason reason)
        {
            if (this._stopped)
                return false;
            if (!this._ready)
                this._pendingReason = reason;
            this._ready = true;

            // 基准可能同步回调并换档, 新目标由采用回调负责.
            var target = Target;
            var requested = Ensure(AdTier.Base, reason);
            if (target.HasValue && target == Target && target != AdTier.Base)
                requested |= Ensure(target.Value, reason);
            return requested;
        }

        /// <summary>展示关闭后推进决策, 等待新目标期间仅补基准.</summary>
        internal void Refill()
        {
            if (this._stopped)
                return;

            // 等待期间只补基准, 旧档任务到期会复核需求, 保留未到期的同档退避.
            this._ready = true;
            this._pendingReason = AdLoadReason.Closed;
            Decision.Advance();
            if (!Target.HasValue)
                Ensure(AdTier.Base, AdLoadReason.Closed);
        }

        /// <summary>停止本格式的决策和两档维护, 不释放共享调度器.</summary>
        internal void Stop()
        {
            this._stopped = true;
            Decision.Stop();

            // 退出后不再接受维护任务提交的请求.
            ClearTarget();
            if (this._preloader.Inventory.TryGet(this._route.Format, BaseId, out var unit))
                AdInventoryMaintenance.Cancel(unit);
        }

        /// <summary>撤销已退出的非基准目标.</summary>
        private void ClearTarget()
        {
            var previous = this._activeTarget;
            this._activeTarget = null;
            AdInventoryMaintenance.Cancel(previous);
        }

        /// <summary>新一轮沿用同一单元时保留等待, 换档时停止旧单元维护.</summary>
        private void OnTargetChanged()
        {
            this._reported = null;
            if (this._activeTarget != null)
            {
                if (Target.HasValue && this._route.AdUnitIds[(int)Target.Value - 1] == this._activeTarget.AdUnitId)
                    this._activeTarget.Retry.BeginRound();
                else
                    ClearTarget();
            }

            // 首次推理可能早于 SDK 就绪.
            if (this._ready && !this._stopped)
                TryPreload(this._pendingReason);
        }

        /// <summary>将实际档位映射到单元, 交由库存层执行加载计划.</summary>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">备货原因.</param>
        /// <param name="parent">自动重试的父请求.</param>
        /// <returns>实际发出加载时为 true.</returns>
        private bool Ensure(AdTier tier, AdLoadReason reason, AdLoadContext parent = null)
        {
            var id = this._route.AdUnitIds[(int)tier - 1];
            var unit = this._preloader.Inventory.GetOrCreate(this._route.Format, id);
            if (tier != AdTier.Base)
                this._activeTarget = unit;

            // 退避或复用缓存时不能清空原有决策结果.
            if (!Maintenance.CanLoad(unit, tier))
                return false;
            if (tier == Target)
                this._reported = null;

            // 发单前固定目标, 失败时允许其他单元继续备货.
            var plan = new AdLoadPlan(reason, DecisionId, Target, tier, parent);
            try
            {
                return this._preloader.TryPreload(unit, plan, Maintenance, OnLoadCompleted);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"单元发单中断, format={unit.Format}, id={id}, 继续检查其他档位. {exception}");
                return false;
            }
        }

        /// <summary>记录当前目标真实结果, 不修改预测.</summary>
        /// <param name="result">本次加载的唯一终态.</param>
        private void OnLoadCompleted(AdLoadResult result)
        {
            if (result.Source.ActualTier.HasValue)
                Report(result.Source.ActualTier.Value, result.Success, result.Source);
        }

        /// <summary>回到前台时只复核基准和实际采用的目标.</summary>
        internal void ReviewInventory()
        {
            if (this._preloader.Inventory.TryGet(this._route.Format, BaseId, out var unit))
                Maintenance.Review(unit, AdTier.Base);
            if (Target.HasValue && this._activeTarget != null)
                Maintenance.Review(this._activeTarget, Target.Value);
        }

        /// <inheritdoc/>
        bool IAdInventoryPolicy.Needs(AdTier tier) => Needs(tier);

        /// <summary>基准常备, 其他单元只在命中当前目标时维护.</summary>
        /// <param name="tier">待确认的档位.</param>
        /// <returns>当前仍需要该档位时为 true.</returns>
        private bool Needs(AdTier tier) => !this._stopped && this._ready && (tier == AdTier.Base || tier == Target);

        /// <inheritdoc/>
        void IAdInventoryPolicy.Request(AdTier tier, AdLoadReason reason, AdLoadContext parent)
        {
            if (Needs(tier))
                Ensure(tier, reason, parent);
        }

        /// <inheritdoc/>
        void IAdInventoryPolicy.Report(AdTier tier, bool? available, AdLoadContext source) => Report(tier, available, source);

        /// <summary>仅为当前目标记录可用性变化.</summary>
        /// <param name="tier">被复核的实际档位.</param>
        /// <param name="available">库存失效时用空值清除去重标记.</param>
        /// <param name="source">原库存的请求关联.</param>
        internal void Report(AdTier tier, bool? available, AdLoadContext source)
        {
            if (this._stopped || tier != Target || this._reported == available)
                return;
            this._reported = available;
            if (available.HasValue)
                this._preloader.Events?.Decision(this._route.Format, DecisionId, tier, available, source);
        }
    }
}
