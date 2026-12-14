using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Inventory.Maintenance
{
    /// <summary>按格式协调库存复核、重试和补货. 每个单元独立持有自己的任务.</summary>
    internal sealed class AdInventoryMaintenance
    {
        private readonly IAdInventoryPolicy _policy; // 重新确认需求并向策略层申请加载.
        private readonly IScheduler _scheduler; // 未注入时仅支持手动加载和展示前复核.
        private readonly AdLifecycleEvents _events; // 可选的重试和过期事件入口.
        internal Func<AdFormat, string, bool> IsReady { private get; set; } // 平台就绪查询.

        /// <summary>绑定当前格式的策略和共享服务.</summary>
        /// <param name="policy">查询需求与反馈可用性的接口.</param>
        /// <param name="scheduler">宿主调度器.</param>
        /// <param name="events">可选采集入口.</param>
        internal AdInventoryMaintenance(IAdInventoryPolicy policy, IScheduler scheduler, AdLifecycleEvents events)
        {
            this._policy = policy;
            this._scheduler = scheduler;
            this._events = events;
        }

        /// <summary>换档或退出时撤销单元任务, 保留已加载的缓存.</summary>
        /// <param name="unit">不再需要维护的单元.</param>
        internal static void Cancel(AdUnitInventory unit)
        {
            unit?.Expiration.Cancel();
            unit?.Retry.Reset();
        }

        /// <summary>检查能否发出新请求, 复用库存时单独反馈可用性.</summary>
        /// <param name="unit">当前候选单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <returns>空闲且没有退避或禁用限制时为 true.</returns>
        internal bool CanLoad(AdUnitInventory unit, AdTier tier)
        {
            // 换回旧目标时复核已停止维护的缓存, 不重复记录加载成功.
            if (unit.State == AdUnitInventoryState.Ready)
            {
                if (!unit.Expiration.Pending && this._scheduler != null && IsReady != null)
                    Review(unit, tier);
                else
                    this._policy.Report(tier, true, unit.LoadContext);
                return false;
            }

            // 在途、已占用和退避中的请求不改变决策, 配置禁用才明确反馈失败.
            if (unit.State != AdUnitInventoryState.Idle)
                return false;
            if (unit.Retry.Disabled)
                this._policy.Report(tier, false, null);
            return !unit.Retry.Blocked;
        }

        /// <summary>在反馈决策前登记维护任务, 使同步换档能立即取消旧任务.</summary>
        /// <param name="unit">实际加载的单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="result">真实加载的终态.</param>
        internal void OnLoadCompleted(AdUnitInventory unit, AdTier tier, AdLoadResult result)
        {
            if (this._scheduler == null || !this._policy.Needs(tier))
                return;

            // 成功后定时检查, 可恢复失败则交给单元自己的退避计数器.
            if (result.Success)
                ScheduleReview(unit, tier);
            else if (result.CanRetry)
                unit.Retry.Schedule(this._scheduler, unit, tier == AdTier.Base, result.Source, this._events,
                    () => this._policy.Request(tier, AdLoadReason.Retry, result.Source));
        }

        /// <summary>为仍有需求的就绪单元安排下一次检查.</summary>
        /// <param name="unit">待维护单元.</param>
        /// <param name="tier">实际档位.</param>
        private void ScheduleReview(AdUnitInventory unit, AdTier tier)
        {
            if (IsReady != null && unit.State == AdUnitInventoryState.Ready && this._policy.Needs(tier))
                unit.Expiration.Schedule(this._scheduler, unit, () => Review(unit, tier));
        }

        /// <summary>定时、恢复前台或重新启用库存时复核, 查询异常后保留下一次检查.</summary>
        /// <param name="unit">已存在的库存.</param>
        /// <param name="tier">实际档位.</param>
        internal void Review(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler == null || IsReady == null || !this._policy.Needs(tier) || unit.State != AdUnitInventoryState.Ready)
                return;

            // 失效时 Check 已排队补货, 查询异常时仍为 Ready 但不能确认本轮成功.
            var ready = Check(unit, tier, IsReady);
            ScheduleReview(unit, tier);
            if (ready)
                this._policy.Report(tier, true, unit.LoadContext);
        }

        /// <summary>展示前与定时复核使用相同的失效处理.</summary>
        /// <param name="unit">待检查单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="isReady">本次平台就绪查询.</param>
        /// <returns>平台确认该库存仍有效时为 true.</returns>
        internal bool Check(AdUnitInventory unit, AdTier tier, Func<AdFormat, string, bool> isReady)
        {
            return unit.Expiration.Check(unit, isReady, source =>
            {
                // 失效同时关联原库存和当前决策, 新的补货不继承旧请求 ID.
                if (source != null && this._policy.Needs(tier))
                    this._events?.InventoryExpired(source, this._policy.DecisionId, this._policy.Target);
                ScheduleRefill(unit, tier, AdLoadReason.Expired);
            });
        }

        /// <summary>过期和展示失败共用异步补货, 实际发单前再次核对需求.</summary>
        /// <param name="unit">已释放的单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">补货原因.</param>
        internal void ScheduleRefill(AdUnitInventory unit, AdTier tier, AdLoadReason reason)
        {
            if (this._scheduler == null || !this._policy.Needs(tier) || unit.State != AdUnitInventoryState.Idle || unit.Retry.Blocked)
                return;

            // 失效只清除原可用结果, 不计为加载失败. 抢先手动加载会撤销此任务.
            this._policy.Report(tier, null, null);
            unit.Expiration.Schedule(this._scheduler, unit, () =>
            {
                if (unit.State == AdUnitInventoryState.Idle)
                    this._policy.Request(tier, reason, null);
            });
        }
    }
}
