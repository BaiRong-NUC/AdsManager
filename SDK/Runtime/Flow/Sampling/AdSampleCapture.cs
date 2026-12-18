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
            // 流程层只在存在订阅时绑定采样入口. 两类订阅共用同一个观察时刻和截止序号.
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
                candidates[index] = new AdCandidate
                {
                    Tier = index + 1,
                    State = (unit?.State ?? AdUnitInventoryState.Idle).ToString(),
                    IsRetrying = unit?.Retry.Pending == true,
                    IsDisabled = unit?.Retry.Disabled == true,
                    CanRequest = unit == null || (unit.State == AdUnitInventoryState.Idle && !unit.Retry.Blocked && !unit.Expiration.Pending)
                };

                // 仅完整明细保留库存来源、缓存时间和配置下界. 远程快照按档号解码状态.
                if (!this._tracker.NeedsCandidateDetails)
                    continue;
                var loaded = unit?.State == AdUnitInventoryState.Ready ? unit.LoadContext?.LoadedAt : null;
                candidates[index].AdUnitId = id;
                candidates[index].LoadId = unit?.LoadContext?.LoadId;
                candidates[index].CacheAgeMs = (long?)(elapsed - loaded)?.TotalMilliseconds;
                if (index > 0 && config.PriceBoundaries != null)
                    candidates[index].LowerBound = index == 1 ? 0 : config.PriceBoundaries[index - 2];
            }

            // 同一时点使用同一个底价提供方. 无法确认有效底价时留空, 不按档位序号猜测价格.
            var readFloor = this._tracker.NeedsCandidateDetails ? source?.FloorUsd : null;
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
