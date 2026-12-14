using System;
using System.IO;
using System.Linq;
using System.Threading;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Statistics;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Statistics
{
    internal static class AdStatisticsTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 当前测试的广告格式.

        /// <summary>验证实际发单与库存终态的分母及跨日行为.</summary>
        internal static void LoadAndDisplay()
        {
            // 首次发单失败后重复返回成功, 只有首个终态有效.
            var clock = new StatisticsClock();
            using var sink = new AdStatisticsSink(utcNow: () => clock.Now);
            var tracker = new AdTracker(sink);
            var data = new AdEventData { LoadId = tracker.NewLoadId(), ActualTier = AdTier.Base, LoadDurationMs = 20 };
            tracker.Track(AdEventType.LoadRequested, Format, data);
            tracker.Track(AdEventType.LoadFailed, Format, data);
            tracker.Track(AdEventType.LoadSucceeded, Format, data);
            TestAssert.That(sink.Read(Format).Tiers.Single().ConsecutiveLoadFailures == 1, "失败后重复成功不能清除失败次数.");

            // 一次实际重试成功后过期, 过期补货成功但没有耗时. 另一个请求仍在途.
            data.LoadId = tracker.NewLoadId();
            data.LoadReason = AdLoadReason.Retry;
            data.LoadDurationMs = 40;
            tracker.Track(AdEventType.LoadRequested, Format, data);
            tracker.Track(AdEventType.LoadSucceeded, Format, data);
            tracker.Track(AdEventType.InventoryExpired, Format, data);
            tracker.Track(AdEventType.InventoryExpired, Format, data);
            data.LoadId = tracker.NewLoadId();
            data.LoadReason = AdLoadReason.Expired;
            data.LoadDurationMs = null;
            tracker.Track(AdEventType.LoadRequested, Format, data);
            tracker.Track(AdEventType.LoadSucceeded, Format, data);
            tracker.Track(AdEventType.LoadRequested, Format, new AdEventData { LoadId = tracker.NewLoadId(), ActualTier = AdTier.Base });

            // 同版位先被拒绝, 再展示失败, 最后成功使用基准兜底.
            data.TargetTier = AdTier.High;
            data.AdUnitId = "base";
            data.Placement = "slot";
            data.ShowId = tracker.NewShowId();
            tracker.Track(AdEventType.ShowRequested, Format, data);
            tracker.Track(AdEventType.ShowRejected, Format, data);
            data.ShowId = tracker.NewShowId();
            tracker.Track(AdEventType.ShowRequested, Format, data);
            tracker.Track(AdEventType.ShowSubmitted, Format, data);
            tracker.Track(AdEventType.ShowFailed, Format, data);
            data.ShowId = tracker.NewShowId();
            tracker.Track(AdEventType.ShowRequested, Format, data);
            tracker.Track(AdEventType.ShowSubmitted, Format, data);
            tracker.Track(AdEventType.ShowSucceeded, Format, data);
            tracker.Track(AdEventType.ShowSucceeded, Format, data);
            tracker.Track(AdEventType.RewardReceived, Format, data);
            tracker.Track(AdEventType.RewardReceived, Format, data);

            // 分母分别排除在途、缺失耗时和未提交的请求. 收益此时尚未结算.
            var pending = sink.Read(Format);
            var tier = pending.Tiers.Single();
            TestAssert.That(tier.Requests == 4 && tier.Retries == 1 && tier.LoadSuccessRate.Equals(2d / 3) &&
                tier.AverageLoadMs.Equals(30d) && tier.ConsecutiveLoadFailures == 0, "在途和无耗时请求不能污染分母.");
            TestAssert.That(tier.ExpirationRate.Equals(0.5) && tier.Utilization.Equals(0.5) &&
                tier.DisplaySuccessRate.Equals(0.5) && tier.Ecpm == null && pending.Session.Rewarded == 1, "库存及奖励应按首次有效回调结算.");
            TestAssert.That(pending.Opportunities.Single().RevenuePerOpportunity == null, "未结算不能当零收入.");

            // 关闭后的真实零收入只结算一次. 读取旧快照时不能看到后来的结果.
            tracker.Track(AdEventType.ShowClosed, Format, data);
            data.RevenueId = tracker.NewRevenueId();
            data.RevenueUsd = 0;
            tracker.Track(AdEventType.RevenueUnmatched, Format, data);
            tracker.Track(AdEventType.RevenuePaid, Format, data);
            tracker.Track(AdEventType.RevenuePaid, Format, data);
            var current = sink.Read(Format);
            var opportunity = current.Opportunities.Single();
            TestAssert.That(opportunity.Requests == 3 && opportunity.Fallbacks == 1 && opportunity.RevenuePerOpportunity.Equals(0d) &&
                current.Baseline("base").Count == 1 && current.Baseline("base").LastEcpm.Equals(0d) &&
                pending.Baseline("base") == null, "真实零收益应与未知和未结算区分.");

            // 下一天未产生新事件也要清空今日统计, 保留本次运行和历史.
            clock.Now += 86400000L;
            var tomorrow = sink.Read(Format);
            TestAssert.That(tomorrow.Today.Displayed == 0 && tomorrow.Session.Displayed == 1 &&
                tomorrow.Lifetime.Requests == 3, "跨日不能清除会话和累计行为.");
        }

        /// <summary>验证后台合并、恢复、早到收益及读写异常隔离.</summary>
        internal static void Persistence()
        {
            // 首次读写均模拟异常, 事件仍应更新内存并允许后续重试.
            var store = new MemoryStatisticsStore { Fail = true };
            var data = new AdEventData { AdUnitId = "base", ActualTier = AdTier.Base };
            using (var sink = new AdStatisticsSink(store))
            {
                var tracker = new AdTracker(sink);
                data.ShowId = tracker.NewShowId();
                tracker.Track(AdEventType.ShowRequested, Format, data);
                tracker.Track(AdEventType.ShowSubmitted, Format, data);
                sink.Flush();
                TestAssert.That(store.Saved == null && sink.Read(Format).Session.Requests == 1, "写失败不能丢失内存统计.");

                // 无新事件也能重新提交失败的保存. 收益先于确认到达, 两次更新只需一次后台写入.
                store.Fail = false;
                sink.Flush();
                TestAssert.That(store.Saved?.Lifetime.Requests == 1, "失败摘要应允许再次保存.");
                data.RevenueId = tracker.NewRevenueId();
                data.RevenueUsd = 0.015;
                tracker.Track(AdEventType.RevenuePaid, Format, data);
                TestAssert.That(sink.Read(Format).Tiers.Single().PaidDisplays == 0, "收益不能代替展示确认.");
                tracker.Track(AdEventType.ShowSucceeded, Format, data);
                TestAssert.That(SpinWait.SpinUntil(() => store.Saved?.Lifetime.Displayed == 1, 5000), "后台未自动提交统计.");
            }

            // 重启后回放同一笔收益, 跨运行去重但会话行为必须从零开始.
            using var restored = new AdStatisticsSink(store);
            var replay = new AdTracker(restored);
            replay.Track(AdEventType.RevenuePaid, Format, data);
            var result = restored.Read(Format);
            TestAssert.That(result.Session.Paid == 0 && result.Lifetime.Paid == 1 && result.Tiers.Single().Ecpm.Equals(15d) &&
                result.Opportunities.Single().FallbackRate == null && result.Baseline("base").MeanLast3Ecpm.Equals(15d),
                "恢复后不得重复结算收益或将未知目标算作兜底.");
        }
    }

    internal sealed class StatisticsClock
    {
        internal long Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // 可推进的读取时刻.
    }

    internal sealed class MemoryStatisticsStore : IAdStatisticsStore
    {
        internal volatile AdStatisticsSnapshot Saved; // 最近一次完整写入的激励统计.
        internal volatile bool Fail; // 模拟存储暂时不可用.

        /// <summary>模拟恢复激励统计或读取失败.</summary>
        /// <param name="format">待恢复格式.</param>
        /// <returns>已保存的摘要.</returns>
        public AdStatisticsSnapshot Load(AdFormat format)
        {
            if (this.Fail)
                throw new IOException("模拟读取失败.");
            return format == AdFormat.REWARDED ? this.Saved : null;
        }

        /// <summary>记录宿主提交的快照.</summary>
        /// <param name="snapshot">待保存的完整摘要.</param>
        public void Save(AdStatisticsSnapshot snapshot)
        {
            if (this.Fail)
                throw new IOException("模拟写入失败.");
            if (snapshot.Format == AdFormat.REWARDED)
                this.Saved = snapshot;
        }
    }
}
