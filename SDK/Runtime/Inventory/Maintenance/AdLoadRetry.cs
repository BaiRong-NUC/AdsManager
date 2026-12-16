using System;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;
using LSFramework.Ads.Inventory.Loading;

namespace LSFramework.Ads.Inventory.Maintenance
{
    /// <summary>一个广告单元的退避状态. 宿主线程串行处理加载结果与延迟回调.</summary>
    internal sealed class AdLoadRetry
    {
        private const int MaxTargetRetries = 2; // 非基准目标每轮允许的自动重试次数, 不含首次请求.
        private const int MaxExponent = 6; // 退避指数上限, 对应最长等待 64 秒.
        private IDisposable _pending; // 尚未执行的重试任务句柄, 空值表示没有等待中的任务.
        private Action _onCancelled; // 仅已登记且未到期的任务持有一次取消通知.
        private int _failures; // 用于计算退避的连续失败次数, 达到指数上限后不再递增.
        private bool _exhausted; // 本轮目标档是否已耗尽自动重试额度.

        internal bool Disabled { get; private set; } // 平台确认配置不可用后, 本次运行内禁止再次发单.

        /// <summary>主动预加载与自动补货共用此限制, 避免绕过等待或本轮次数上限.</summary>
        internal bool Blocked => Disabled || this._exhausted || this._pending != null;
        internal bool Pending => this._pending != null; // 仅实际等待中的请求属于退避.

        /// <summary>禁用配置错误的单元, 换档时也不能恢复它.</summary>
        internal void Disable()
        {
            Disabled = true;
            Reset();
        }

        /// <summary>成功、退出或不再需要该档时清除退避记录.</summary>
        internal void Reset()
        {
            // 先解绑原任务, 即使取消事件发生重入也不会重复通知.
            var cancelled = this._onCancelled;
            this._onCancelled = null;
            this._pending?.Dispose();
            this._pending = null;
            this._failures = 0;
            this._exhausted = false;
            cancelled?.Invoke();
        }

        /// <summary>新一轮沿用同一目标时恢复重试额度, 保留已开始的等待.</summary>
        internal void BeginRound()
        {
            this._failures = 0;
            this._exhausted = false;
        }

        /// <summary>仅在确认加载失败后登记一次退避, 到期交回库存维护流程核实需求.</summary>
        /// <param name="scheduler">宿主提供的可取消调度器.</param>
        /// <param name="unit">失败的实际单元, 用于日志定位.</param>
        /// <param name="isBase">基准档持续补货, 其他档位每轮限制两次自动重试.</param>
        /// <param name="source">安排退避的原失败请求.</param>
        /// <param name="events">记录实际登记与取消的可选采集入口.</param>
        /// <param name="retry">到期后复核当前档位与库存的操作.</param>
        internal void Schedule(IScheduler scheduler, AdUnitInventory unit, bool isBase,
            AdLoadContext source, AdLifecycleEvents events, Action retry)
        {
            if (Blocked)
                return;

            // 首次失败等待 2 秒, 指数最多为 6, 长时间无填充时保持 64 秒间隔.
            this._failures = Math.Min(this._failures + 1, MaxExponent);
            if (!isBase && this._failures > MaxTargetRetries)
            {
                this._exhausted = true;
                AdsLog.Info($"目标档本轮重试已用尽, format={unit.Format}, id={unit.AdUnitId}.");
                return;
            }

            // 到期先解除等待, 同步加载失败时才能登记下一次退避.
            var seconds = 1 << this._failures;
            var delay = TimeSpan.FromSeconds(seconds);
            try
            {
                this._pending = scheduler.Schedule(delay, () =>
                {
                    // 到期执行不属于取消, 同步失败可以登记新任务.
                    this._onCancelled = null;
                    this._pending = null;
                    retry();
                });
                if (events != null)
                {
                    this._onCancelled = () => events.RetryChanged(source, null);
                    events.RetryChanged(source, delay);
                }
                AdsLog.Info($"安排加载重试, format={unit.Format}, id={unit.AdUnitId}, delaySeconds={seconds}.");
            }
            catch (Exception exception)
            {
                AdsLog.Error($"安排重试失败, format={unit.Format}, id={unit.AdUnitId}, 保留原加载反馈. {exception}");
            }
        }
    }
}
