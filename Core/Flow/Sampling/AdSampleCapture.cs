using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow.Sampling
{
    /// <summary>只读取已存在的库存和宿主信息, 不启动加载、复核或换档.</summary>
    internal sealed class AdSampleCapture
    {
        private readonly AdFlowConfig _config; // 当前管理器的档位和宿主输入.
        private readonly AdInventory _inventory; // 共享库存的只读查询入口.
        private readonly AdTracker _tracker; // 提供同毫秒历史截止序号.
        private readonly TimeSpan _started; // 管理器启动时间.

        /// <summary>在首轮决策之前绑定样本来源.</summary>
        /// <param name="config">当前配置.</param>
        /// <param name="inventory">两种格式共用的库存.</param>
        /// <param name="tracker">已开启的采集器.</param>
        /// <param name="started">启动时的单调时间.</param>
        internal AdSampleCapture(AdFlowConfig config, AdInventory inventory, AdTracker tracker, TimeSpan started)
        {
            this._config = config;
            this._inventory = inventory;
            this._tracker = tracker;
            this._started = started;
        }

        /// <summary>用同一个观察时刻固定所有候选, 不用结果回填历史.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="elapsed">与库存同源的时钟读数.</param>
        /// <returns>允许部分宿主字段缺失的样本.</returns>
        internal AdTrainingSample Capture(AdFormat format, TimeSpan elapsed)
        {
            var now = DateTimeOffset.Now;
            var sample = new AdTrainingSample
            {
                CapturedUtcMs = now.ToUnixTimeMilliseconds(), ThroughSequence = this._tracker.LastSequence,
                LocalHour = now.Hour, DayOfWeek = (int)now.DayOfWeek, OffsetMinutes = (int)now.Offset.TotalMinutes,
                SessionDurationMs = (long)(elapsed - this._started).TotalMilliseconds
            };

            // 宿主数据失败只影响样本完整度, 不影响正式决策和广告展示.
            var source = this._config.Samples;
            try
            {
                sample.Environment = source?.Environment?.Invoke() ?? default;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取样本环境失败, format={format}, 保留库存快照. {exception}");
            }

            // 每个时点独立取值, 游戏统计读取失败时仍保留环境与候选.
            try
            {
                sample.Player = source?.Player?.Invoke()?.Normalize();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取游戏统计失败, format={format}, 玩家快照留空. {exception}");
            }

            // 未初始化过的候选是空闲单元, 不为了采集而创建库存.
            var route = format == AdFormat.INTER ? this._config.InterstitialRoute : this._config.RewardedRoute;
            if (route == null)
            {
                sample.Candidates = Array.Empty<AdCandidate>();
                return sample;
            }
            var candidates = new AdCandidate[route.AdUnitIds.Count];
            for (var index = 0; index < candidates.Length; index++)
            {
                var id = route.AdUnitIds[index];
                this._inventory.TryGet(format, id, out var unit);
                var loaded = unit?.State == AdUnitInventoryState.Ready ? unit.LoadContext?.LoadedAt : null;
                candidates[index] = new AdCandidate
                {
                    Tier = index + 1, AdUnitId = id, State = (unit?.State ?? AdUnitInventoryState.Idle).ToString(),
                    LoadId = unit?.LoadContext?.LoadId, IsRetrying = unit?.Retry.Pending == true,
                    CacheAgeMs = (long?)(elapsed - loaded)?.TotalMilliseconds
                };

                // 无法确认有效底价时留空, 不按档位序号猜测价格.
                try
                {
                    var floor = source?.FloorUsd?.Invoke(format, id);
                    if (floor >= 0 && floor <= double.MaxValue)
                        candidates[index].FloorUsd = floor;
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"读取样本底价失败, format={format}, id={id}, 底价留空. {exception}");
                }
            }
            sample.Candidates = candidates;
            return sample;
        }
    }
}
