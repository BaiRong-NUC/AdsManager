using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Inventory
{
    /// <summary>每个单元独立维护一次复核或补货任务, 由平台判断库存是否失效.</summary>
    internal sealed class AdExpiration
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1); // 两次定时复核的间隔.
        private IDisposable _pending; // 当前库存的定时复核或失效后的延迟补货.
        private int _version; // 隔离取消后的回调和查询期间被替换的库存.
        private bool _checking; // 防止平台同步回调重复进入当前单元的复核.
        private TimeSpan? _loadedAt; // 调度器记录的加载成功时刻, 仅用于诊断.

        internal bool Pending => this._pending != null; // 是否已安排本单元的维护任务.

        /// <summary>单元换档、退出或状态变化时撤销旧任务.</summary>
        internal void Cancel()
        {
            this._version++;
            this._pending?.Dispose();
            this._pending = null;
        }

        /// <summary>记录本次加载时间, 不按缓存年龄强制过期.</summary>
        /// <param name="elapsed">共享时钟的当前读数.</param>
        internal void RecordLoaded(TimeSpan elapsed)
        {
            this._loadedAt = elapsed;
        }

        /// <summary>就绪时等待一分钟复核, 失效后排队补货以避开展示选档过程.</summary>
        /// <param name="scheduler">宿主线程调度器.</param>
        /// <param name="unit">持有该任务的库存.</param>
        /// <param name="callback">到期后由路由复核需求并执行的操作.</param>
        internal void Schedule(IScheduler scheduler, AdUnitInventory unit, Action callback)
        {
            // 前台复核和重复预加载都不能推迟已登记的检查.
            if (Pending)
                return;

            var version = this._version;
            var delay = unit.State == AdUnitInventoryState.Ready ? Interval : TimeSpan.Zero;
            try
            {
                // 先解除当前任务, 允许回调为下一次检查或补货登记新任务.
                this._pending = scheduler.Schedule(delay, () =>
                {
                    if (version != this._version)
                        return;

                    this._pending = null;
                    callback();
                });
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"库存维护调度失败, format={unit.Format}, id={unit.AdUnitId}, 保留手动预加载入口. {exception}");
            }
        }

        /// <summary>复核同一批库存, 只有明确失效才释放并通知路由.</summary>
        /// <param name="unit">待复核的单元.</param>
        /// <param name="isReady">平台实时就绪查询.</param>
        /// <param name="expired">释放库存后通知路由安排补货.</param>
        /// <returns>查询确认当前库存仍可使用时返回 true.</returns>
        internal bool Check(AdUnitInventory unit, Func<AdFormat, string, bool> isReady, Action expired)
        {
            if (this._checking || unit.State != AdUnitInventoryState.Ready)
                return false;

            // 查询异常无法证明库存失效, 保留原库存并跳过本次展示.
            var version = this._version;
            bool ready;
            try
            {
                this._checking = true;
                ready = isReady(unit.Format, unit.AdUnitId);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"平台就绪查询失败, format={unit.Format}, id={unit.AdUnitId}, 保留库存. {exception}");
                return false;
            }
            finally
            {
                this._checking = false;
            }

            // 平台查询可能同步触发占用、重新加载或退出, 旧结果不能修改新库存.
            if (version != this._version || unit.State != AdUnitInventoryState.Ready)
                return false;
            if (ready)
                return true;

            unit.MarkUnavailable();
            AdsLog.Info($"平台库存失效, format={unit.Format}, id={unit.AdUnitId}, loadedAt={this._loadedAt}.");
            expired();
            return false;
        }
    }
}
