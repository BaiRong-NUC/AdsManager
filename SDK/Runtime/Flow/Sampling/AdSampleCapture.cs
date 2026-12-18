using System;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow.Sampling
{
    /// <summary>只读取已存在的库存和宿主信息, 不启动加载、复核或换档.</summary>
    internal sealed class AdSampleCapture
    {
        private readonly AdFlowConfig _config; // 当前管理器的档位和宿主输入.
        private readonly AdInventory _inventory; // 共享库存的只读查询入口.
        private readonly AdTracker _tracker; // 提供同毫秒历史截止序号.

        /// <summary>在首轮决策之前绑定样本来源.</summary>
        /// <param name="config">当前配置.</param>
        /// <param name="inventory">两种格式共用的库存.</param>
        /// <param name="tracker">已开启的采集器.</param>
        internal AdSampleCapture(AdFlowConfig config, AdInventory inventory, AdTracker tracker)
        {
            this._config = config;
            this._inventory = inventory;
            this._tracker = tracker;
        }

        /// <summary>用同一个观察时刻固定所有候选, 不用结果回填历史.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="elapsed">与库存同源的时钟读数.</param>
        /// <returns>允许部分宿主字段缺失的样本.</returns>
        internal AdDecisionSnapshot Capture(AdFormat format, TimeSpan elapsed)
        {
            // 只有训练出口且动态授权关闭时, 跳过候选遍历与宿主底价回调.
            if (!this._tracker.CanCapture())
                return null;
            var source = this._config.Diagnostics;
            var sample = new AdDecisionSnapshot
            {
                CapturedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ThroughSequence = this._tracker.LastSequence,
                PolicyVersion = source?.PolicyVersion,
                ConfigVersion = source?.ConfigVersion,
                ModelVersion = source?.ModelVersion,
                IsTest = source?.TestTraffic == true
            };

            // 记录已有候选, 不为了采集创建库存.
            var config = format == AdFormat.INTER ? this._config.Interstitial : this._config.Rewarded;
            if (config == null)
            {
                sample.Candidates = Array.Empty<AdCandidate>();
                return sample;
            }
            // 先一次性冻结库存. 底价由外部提供, 读取时即使触发新的加载回调也不能改变后面候选的状态.
            var candidates = new AdCandidate[config.AdUnitIds.Count];
            for (var index = 0; index < candidates.Length; index++)
            {
                var id = config.AdUnitIds[index];
                this._inventory.TryGet(format, id, out var unit);
                var loaded = unit?.State == AdUnitInventoryState.Ready ? unit.LoadContext?.LoadedAt : null;
                candidates[index] = new AdCandidate
                {
                    Tier = index + 1,
                    AdUnitId = id,
                    State = (unit?.State ?? AdUnitInventoryState.Idle).ToString(),
                    LoadId = unit?.LoadContext?.LoadId,
                    IsRetrying = unit?.Retry.Pending == true,
                    IsDisabled = unit?.Retry.Disabled == true,
                    CanRequest = unit == null || (unit.State == AdUnitInventoryState.Idle && !unit.Retry.Blocked && !unit.Expiration.Pending),
                    CacheAgeMs = (long?)(elapsed - loaded)?.TotalMilliseconds
                };

                // 区间下界来自选档配置, 与平台实际底价分别记录.
                if (index > 0 && config.PriceBoundaries != null)
                    candidates[index].LowerBound = index == 1 ? 0 : config.PriceBoundaries[index - 2];
            }

            // 同一时点使用同一个底价提供方. 无法确认有效底价时留空, 不按档位序号猜测价格.
            var readFloor = source?.FloorUsd;
            for (var index = 0; readFloor != null && index < candidates.Length; index++)
            {
                var id = candidates[index].AdUnitId;
                try
                {
                    var floor = readFloor(format, id);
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
