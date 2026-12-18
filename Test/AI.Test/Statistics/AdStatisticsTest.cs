using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Statistics
{
    internal static class AdStatisticsTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 独立验证激励序列.

        /// <summary>模拟两次展示, 第一笔收益晚于第二笔返回.</summary>
        internal static void LoadAndDisplay()
        {
            var now = new StrongBox<long>(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var sink = new AdStatisticsSink(utcNow: () => now.Value);
            var tracker = new AdTracker(sink);
            var first = new AdEventData { ShowId = tracker.NewShowId(), RevenueId = tracker.NewRevenueId(), RevenueUsd = 0.015 };
            var second = new AdEventData { ShowId = tracker.NewShowId(), RevenueId = tracker.NewRevenueId(), RevenueUsd = 0 };

            // 展示成功去重, 收益未到时窗口保持为空.
            foreach (var data in new[] { first, second })
            {
                tracker.Track(AdEventType.ShowSubmitted, Format, data);
                tracker.Track(AdEventType.ShowSucceeded, Format, data);
                tracker.Track(AdEventType.ShowSucceeded, Format, data);
            }
            var pending = sink.Read(Format);

            // 逆序结算并重复投递, 零值有效, 旧快照不能随新回调变化.
            tracker.Track(AdEventType.RevenuePaid, Format, second);
            tracker.Track(AdEventType.RevenuePaid, Format, first);
            tracker.Track(AdEventType.RevenuePaid, Format, first);
            var result = sink.Read(Format);
            TestAssert.That(pending.RecentEcpm.Count == 0 && result.Paid == 2 && result.TodayDisplayed == 2 &&
                result.RecentEcpm.SequenceEqual(new[] { 0d, 15d }), "收益未按展示顺序结算.");

            // 跨日只重置今日计数.
            now.Value += 86400000L;
            var tomorrow = sink.Read(Format);
            TestAssert.That(tomorrow.TodayDisplayed == 0 && tomorrow.SessionDisplayed == 2 && tomorrow.Paid == 2, "跨日计数错误.");
        }

        /// <summary>验证写失败重试、提前收益和跨运行去重.</summary>
        internal static void Persistence()
        {
            var store = new MemoryStatisticsStore { Fail = true };
            var data = new AdEventData { ShowId = "show", RevenueId = "paid", RevenueUsd = 0.015 };
            using (var sink = new AdStatisticsSink(store))
            {
                // 读写故障期间, 收益先到也不能伪造展示.
                var tracker = new AdTracker(sink);
                tracker.Track(AdEventType.ShowSubmitted, Format, data);
                tracker.Track(AdEventType.RevenuePaid, Format, data);
                sink.Flush();
                TestAssert.That(store.Saved == null && sink.Read(Format).Paid == 0, "未确认展示即结算.");

                // 无新事件仍能重试保存, 随后确认展示触发后台写入.
                store.Fail = false;
                sink.Flush();
                TestAssert.That(store.Saved?.Paid == 0, "失败后未能重试保存.");
                tracker.Track(AdEventType.ShowSucceeded, Format, data);
                TestAssert.That(SpinWait.SpinUntil(() => store.Saved?.Paid == 1, 5000), "后台未自动提交统计.");
            }

            // 重启后回放相同收益, 只保留一笔历史.
            using var restored = new AdStatisticsSink(store);
            new AdTracker(restored).Track(AdEventType.RevenuePaid, Format, data);
            var result = restored.Read(Format);
            TestAssert.That(result.SessionDisplayed == 0 && result.Paid == 1 && result.RecentEcpm.Single().Equals(15d), "恢复后重复结算.");
        }

        /// <summary>从 v2 价格和暂存收益开始, 验证三笔窗口、真实零、重启和乱序结算.</summary>
        internal static void ConfirmedWindow()
        {
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, Format + ".json");
            var store = new AdStatisticsFileStore(directory.FullName);
            try
            {
                // v2 已结算一笔, 第二笔仅收到收益. 旧展示时间无法逐笔还原, 仍保留原价格用于模型.
                File.WriteAllText(path, """
                    {"Version":2,"Format":1,"Displayed":1,"Paid":1,"Prices":[{"key":1,"value":12}],
                     "Shows":[{"Id":"old","Order":1,"RevenueId":"a"},{"Id":"early","Order":0,"RevenueId":"b","Ecpm":8}]}
                    """);
                var pending = new AdEventData { ShowId = "pending", ShowSource = AdShowSource.ProbeFallback };
                using (var first = new AdStatisticsSink(store))
                {
                    var tracker = new AdTracker(first);
                    var migrated = first.Read(Format);
                    TestAssert.That(migrated.RecentShows.Count == 0 && migrated.RecentEcpm.Single().Equals(12d), "v2 价格窗口迁移错误.");
                    tracker.Track(AdEventType.ShowSucceeded, Format, new AdEventData { ShowId = "early" });
                    tracker.Track(AdEventType.ShowSubmitted, Format, pending);
                    tracker.Track(AdEventType.ShowSucceeded, Format, pending);

                    // 第四笔先返回零收入再确认, 提交但未展示的失败记录不应占用窗口.
                    var zero = new AdEventData { ShowId = "zero", ShowSource = AdShowSource.Normal, RevenueId = "d", RevenueUsd = 0 };
                    tracker.Track(AdEventType.ShowSubmitted, Format, zero);
                    tracker.Track(AdEventType.RevenuePaid, Format, zero);
                    tracker.Track(AdEventType.ShowSucceeded, Format, zero);
                    var failed = new AdEventData { ShowId = "failed" };
                    tracker.Track(AdEventType.ShowSubmitted, Format, failed);
                    tracker.Track(AdEventType.ShowFailed, Format, failed);
                }

                // 重启恢复完整三笔, 迟到收益补中间一笔, 同一回调重复到达不能改变已读取快照或重复计数.
                using var restored = new AdStatisticsSink(store);
                var before = restored.Read(Format).RecentShows;
                var next = new AdTracker(restored);
                pending.RevenueId = "c";
                pending.RevenueUsd = 0.0065;
                next.Track(AdEventType.RevenuePaid, Format, pending);
                next.Track(AdEventType.RevenuePaid, Format, pending);
                var result = restored.Read(Format);
                TestAssert.That(before.Select(row => row.Order).SequenceEqual([4L, 3L, 2L]) && before.All(row => row.DisplayedUtcMs > 0)
                    && before[0].IsSettled && before[0].RevenueUsd == 0 && before[0].RevenueUtcMs.HasValue
                    && !before[1].IsSettled && before[1].RevenueUsd == null && before[1].Source == AdShowSource.ProbeFallback
                    && before[2].Ecpm.Equals(8d) && before[2].RevenueUtcMs == null, "确认顺序、来源或待结算状态错误.");
                TestAssert.That(result.Paid == 4 && result.RecentEcpm.SequenceEqual([0d, 6.5, 8, 12])
                    && result.RecentShows[1].RevenueUsd.Equals(pending.RevenueUsd) && result.RecentShows[1].RevenueUtcMs.HasValue
                    && restored.Read(AdFormat.INTER).RecentShows.Count == 0, "迟到收益未补到原格式或原展示.");

                // 第五笔将最早一笔移出确认窗口, 价格窗口仍保留所有已结算项.
                var latest = new AdEventData { ShowId = "latest", ShowSource = AdShowSource.ReusedProbe };
                next.Track(AdEventType.ShowSubmitted, Format, latest);
                next.Track(AdEventType.ShowSucceeded, Format, latest);
                var window = restored.Read(Format);
                TestAssert.That(window.RecentShows.Select(row => row.ShowId).SequenceEqual(["latest", "zero", "pending"])
                    && window.RecentEcpm.Count == 4, "新增待结算展示挤掉了有效价格或窗口超限.");
            }
            finally
            {
                // 仅删除当前测试写入的格式文件.
                File.Delete(path);
                directory.Delete();
            }
        }

        /// <summary>旧摘要保留计数, 不猜测多个单元的展示顺序.</summary>
        internal static void Legacy()
        {
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, Format + ".json");
            try
            {
                // 模拟旧版格式文件, 额外的单元窗口不再参与推理.
                File.WriteAllText(path, """{"Version":1,"Format":1,"Lifetime":{"Displayed":7,"Paid":5,"LastShowUtcMs":42},"Today":{"Displayed":1},"RevenueRows":[]}""");
                using var sink = new AdStatisticsSink(new AdStatisticsFileStore(directory.FullName));
                var result = sink.Read(Format);
                TestAssert.That(result.Paid == 5 && result.LastShowUtcMs == 42 && result.RecentEcpm.Count == 0
                    && result.RecentShows.Count == 0, "旧统计迁移错误.");
            }
            finally
            {
                // 仅清理本次测试的文件和空目录.
                File.Delete(path);
                directory.Delete();
            }
        }
    }

    internal sealed class MemoryStatisticsStore : IAdStatisticsStore
    {
        internal volatile AdStatisticsSnapshot Saved; // 最近成功保存的摘要.
        internal volatile bool Fail; // 模拟存储失败.

        /// <inheritdoc/>
        public AdStatisticsSnapshot Load(AdFormat format)
        {
            if (this.Fail)
                throw new IOException("模拟读取失败.");
            return format == AdFormat.REWARDED ? this.Saved : null;
        }

        /// <inheritdoc/>
        public void Save(AdStatisticsSnapshot snapshot)
        {
            if (this.Fail)
                throw new IOException("模拟保存失败.");
            if (snapshot.Format == AdFormat.REWARDED)
                this.Saved = snapshot;
        }
    }
}
