using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Statistics.Metrics;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Statistics
{
    /// <summary>单格式增量统计, 不依赖平台、路由或决策历史.</summary>
    internal sealed class AdStatistics
    {
        private const int LinkLimit = 128; // 每类关联的容量, 限制长期运行和存盘成本.
        private readonly AdStatisticsSnapshot _state; // 当前格式唯一可变摘要.

        /// <summary>恢复累计值, 本次运行从零开始.</summary>
        /// <param name="state">校验后的摘要.</param>
        internal AdStatistics(AdStatisticsSnapshot state)
        {
            this._state = state;
            this._state.Session = new AdBehaviorStatistics();
        }

        /// <summary>跨 UTC 日后重置今日计数, 不回退到较早的日期.</summary>
        /// <param name="utcMs">当前 UTC 毫秒数.</param>
        private void AdvanceDay(long utcMs)
        {
            var day = utcMs / 86400000L;
            if (day <= this._state.UtcDay)
                return;
            this._state.UtcDay = day;
            this._state.Today = new AdBehaviorStatistics();
        }

        /// <summary>即使当天尚未收到事件也返回正确的今日统计.</summary>
        /// <param name="utcMs">读取时刻.</param>
        /// <param name="persist">是否包含恢复用关联.</param>
        /// <returns>独立摘要.</returns>
        internal AdStatisticsSnapshot Snapshot(long utcMs, bool persist)
        {
            AdvanceDay(utcMs);
            var copy = this._state.Copy(persist);
            copy.CapturedUtcMs = utcMs;
            return copy;
        }

        /// <summary>按业务键匹配实际发单和原始展示机会.</summary>
        /// <param name="item">采集器已排序的事件.</param>
        /// <returns>本次事件是否改变摘要.</returns>
        internal bool Apply(AdEvent item)
        {
            AdvanceDay(item.TimestampUtc);
            switch (item.EventType)
            {
                case AdEventType.LoadRequested:
                case AdEventType.LoadSucceeded:
                case AdEventType.LoadFailed:
                case AdEventType.InventoryExpired:
                    return Load(item.EventType, item.Data);
                case AdEventType.ShowRequested:
                case AdEventType.ShowRejected:
                case AdEventType.ShowSubmitted:
                case AdEventType.ShowSucceeded:
                case AdEventType.ShowFailed:
                case AdEventType.RewardReceived:
                case AdEventType.RevenuePaid:
                    return Show(item);
                default:
                    // 关闭不移除关联, 收益允许迟到. 预约重试不计为真实发单.
                    return false;
            }
        }

        /// <summary>取得实际档位的累计统计.</summary>
        /// <param name="tier">请求或提交时固定的档位.</param>
        /// <returns>可增量更新的计数.</returns>
        private AdTierStatistics Tier(AdTier tier)
        {
            var row = this._state.TierRows.Find(value => value.Tier == tier);
            if (row != null)
                return row;
            row = new AdTierStatistics { Tier = tier };
            this._state.TierRows.Add(row);
            return row;
        }

        /// <summary>只允许一次发单、一次终态和一次库存消耗.</summary>
        /// <param name="type">加载或过期事件.</param>
        /// <param name="data">真实加载来源.</param>
        /// <returns>是否更新计数.</returns>
        private bool Load(AdEventType type, AdEventData data)
        {
            // 重试使用新的 LoadId, 复用库存不会进入发单分支.
            if (string.IsNullOrEmpty(data.LoadId))
                return false;
            var loads = this._state.Loads;
            var link = loads.Find(value => value.Id == data.LoadId);
            if (type == AdEventType.LoadRequested)
            {
                if (link != null || !data.ActualTier.HasValue)
                    return false;
                if (loads.Count >= LinkLimit)
                    loads.RemoveAt(Math.Max(0, loads.FindIndex(value => value.Finished || value.Loaded == false)));
                loads.Add(new LoadLink { Id = data.LoadId, Tier = data.ActualTier.Value });
                var row = Tier(data.ActualTier.Value);
                row.Requests++;
                if (data.LoadReason == AdLoadReason.Retry)
                    row.Retries++;
                return true;
            }

            // 只有已成功且未使用的库存能过期.
            if (link == null || link.Finished)
                return false;
            if (type == AdEventType.InventoryExpired)
            {
                if (link.Loaded != true)
                    return false;
                link.Finished = true;
                Tier(link.Tier).Expired++;
                return true;
            }

            // 首个终态固定结果, 避免重复回调改变成功率.
            if (link.Loaded.HasValue)
                return false;
            link.Loaded = type == AdEventType.LoadSucceeded;
            Tier(link.Tier).Complete(link.Loaded.Value, data.LoadDurationMs);
            return true;
        }

        /// <summary>查找或创建原目标与版位对应的分组.</summary>
        /// <param name="link">展示请求关联.</param>
        /// <returns>原机会累计值.</returns>
        private AdOpportunityStatistics Opportunity(ShowLink link)
        {
            var rows = this._state.OpportunityRows;
            var row = rows.Find(value => value.Placement == link.Placement && value.TargetTier == link.Target);
            if (row != null)
                return row;
            row = new AdOpportunityStatistics { Placement = link.Placement, TargetTier = link.Target };
            rows.Add(row);
            return row;
        }

        /// <summary>在互斥判断前计入请求, 提交后绑定实际库存.</summary>
        /// <param name="item">展示相关事件.</param>
        /// <returns>是否首次处理该阶段.</returns>
        private bool Show(AdEvent item)
        {
            var data = item.Data;
            if (string.IsNullOrEmpty(data.ShowId))
                return false;
            var shows = this._state.Shows;
            var link = shows.Find(value => value.Id == data.ShowId);

            // 被拦截的请求也占用一次业务机会.
            if (item.EventType == AdEventType.ShowRequested)
            {
                if (link != null)
                    return false;
                if (shows.Count >= LinkLimit)
                    shows.RemoveAt(Math.Max(0, shows.FindIndex(value => value.Failed || value.Displayed && value.Usd.HasValue)));
                link = new ShowLink { Id = data.ShowId, Placement = data.Placement, Target = data.TargetTier };
                shows.Add(link);
                Opportunity(link).Requests++;
                Behavior(value => value.Requests++);
                return true;
            }

            // 仅接受同一请求的首次拦截或提交, 不按当前决策猜测原请求.
            if (link == null || link.Failed)
                return false;
            if (!link.Actual.HasValue)
            {
                if (item.EventType == AdEventType.ShowRejected)
                {
                    link.Failed = true;
                    Opportunity(link).Rejected++;
                    return true;
                }
                if (item.EventType != AdEventType.ShowSubmitted || !data.ActualTier.HasValue)
                    return false;
                link.Actual = data.ActualTier;
                link.Unit = data.AdUnitId;
                link.LoadId = data.LoadId;
                Tier(link.Actual.Value).Submitted++;
                return true;
            }

            // 展示、奖励与收益到达次序独立, 任意阶段的重复通知都不能重复累计.
            var tier = Tier(link.Actual.Value);
            switch (item.EventType)
            {
                case AdEventType.ShowFailed when !link.Displayed:
                    link.Failed = true;
                    tier.DisplayFailures++;
                    tier.ConsecutiveDisplayFailures++;
                    Opportunity(link).Failed++;
                    return true;
                case AdEventType.ShowSucceeded when !link.Displayed:
                    Display(link, tier, item.TimestampUtc);
                    return true;
                case AdEventType.RewardReceived when !link.Rewarded && item.Format == AdFormat.REWARDED:
                    link.Rewarded = true;
                    if (link.Displayed)
                        Behavior(value => value.Rewarded++);
                    return true;
                case AdEventType.RevenuePaid when !link.Usd.HasValue:
                    return Pay(item, link, tier);
                default:
                    return false;
            }
        }

        /// <summary>平台确认展示后才计算库存利用率和兜底次数.</summary>
        /// <param name="link">原展示机会.</param>
        /// <param name="tier">实际提交档位.</param>
        /// <param name="time">平台确认时间.</param>
        private void Display(ShowLink link, AdTierStatistics tier, long time)
        {
            // 只消耗同一库存一次, 无加载关联时仍保留展示事实.
            link.Displayed = true;
            tier.Displayed++;
            tier.ConsecutiveDisplayFailures = 0;
            var load = this._state.Loads.Find(value => value.Id == link.LoadId && value.Tier == tier.Tier);
            if (load != null && load.Loaded == true && !load.Finished)
            {
                load.Finished = true;
                tier.Used++;
            }

            // 目标未知时不推断兜底, 已先到达的奖励和收入在此结算.
            var opportunity = Opportunity(link);
            opportunity.Displayed++;
            if (link.IsFallback)
                opportunity.Fallbacks++;
            Behavior(value =>
            {
                value.Displayed++;
                value.LastShowUtcMs = time;
                if (link.Rewarded)
                    value.Rewarded++;
            });
            if (link.Usd.HasValue)
                Settle(link, tier);
        }

        /// <summary>按实际单元记录收入, 不把未知、无效或重复金额写入窗口.</summary>
        /// <param name="item">已归属收益事件.</param>
        /// <param name="link">原展示关联.</param>
        /// <param name="tier">实际提交档位.</param>
        /// <returns>是否接受该笔收入.</returns>
        private bool Pay(AdEvent item, ShowLink link, AdTierStatistics tier)
        {
            // 同一笔收益即使被错误转发给另一机会也只记录一次.
            var data = item.Data;
            if (string.IsNullOrEmpty(data.RevenueId) || string.IsNullOrEmpty(link.Unit) ||
                !(data.RevenueUsd >= 0) || double.IsInfinity(data.RevenueUsd.Value * 1000) ||
                this._state.Shows.Exists(value => value.RevenueId == data.RevenueId))
                return false;

            // 真实收益回调独立于展示确认, 先维护 V1 需要的时间序列.
            link.RevenueId = data.RevenueId;
            link.Usd = data.RevenueUsd;
            var rows = this._state.RevenueRows;
            var row = rows.Find(value => value.AdUnitId == link.Unit && value.Tier == tier.Tier);
            if (row == null)
            {
                row = new AdRevenueStatistics { AdUnitId = link.Unit, Tier = tier.Tier };
                rows.Add(row);
            }
            row.Add(link.Usd.Value, item.TimestampUtc, data.Network);
            Behavior(value =>
            {
                value.Paid++;
                value.RevenueUsd += link.Usd.Value;
            });

            // 两个事件中后到的事件负责结算一次.
            if (link.Displayed)
                Settle(link, tier);
            return true;
        }

        /// <summary>实际档计算 eCPM, 原目标计算机会收益.</summary>
        /// <param name="link">已收到收益且成功展示的关联.</param>
        /// <param name="tier">实际展示档位.</param>
        private void Settle(ShowLink link, AdTierStatistics tier)
        {
            if (!link.Usd.HasValue)
                return;
            var usd = link.Usd.Value;
            tier.PaidDisplays++;
            tier.RevenueUsd += usd;
            var opportunity = Opportunity(link);
            opportunity.PaidDisplays++;
            opportunity.RevenueUsd += usd;
            if (link.IsFallback)
                opportunity.FallbackUsd += usd;
        }

        /// <summary>同时更新运行、今日与累计行为.</summary>
        /// <param name="update">单个时间范围的更新操作.</param>
        private void Behavior(Action<AdBehaviorStatistics> update)
        {
            update(this._state.Session);
            update(this._state.Today);
            update(this._state.Lifetime);
        }
    }
}
