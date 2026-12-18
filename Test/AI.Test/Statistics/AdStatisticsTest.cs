using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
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

        /// <summary>从空目录写出首版统计存档, 验证三笔展示、真实零、重启和乱序结算.</summary>
        internal static void ConfirmedWindow()
        {
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, Format + ".json");
            var store = new AdStatisticsFileStore(directory.FullName);
            try
            {
                // 首笔正常结算, 第二笔收益比确认更早到达. 在确认前保存, 检查暂存收入和时间能否一起恢复.
                var early = new AdEventData { ShowId = "early", ShowSource = AdShowSource.Base, RevenueId = "b", RevenueUsd = 0.008 };
                using (var initial = new AdStatisticsSink(store))
                {
                    var tracker = new AdTracker(initial);
                    var paid = new AdEventData { ShowId = "first", ShowSource = AdShowSource.Normal, RevenueId = "a", RevenueUsd = 0.012 };
                    tracker.Track(AdEventType.ShowSubmitted, Format, paid);
                    tracker.Track(AdEventType.ShowSucceeded, Format, paid);
                    tracker.Track(AdEventType.RevenuePaid, Format, paid);
                    tracker.Track(AdEventType.ShowSubmitted, Format, early);
                    tracker.Track(AdEventType.RevenuePaid, Format, early);
                }

                // 直接检查磁盘上的版本与三个必需集合, 暂存收入只能在展示确认后进入已结算窗口.
                var file = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
                var links = file.GetProperty("Shows");
                TestAssert.That(file.GetProperty("Version").GetInt32() == 1 && file.GetProperty("RecentShows").GetArrayLength() == 1
                    && file.GetProperty("Prices").GetArrayLength() == 1 && links.GetArrayLength() == 2, "首版统计存档的版本或窗口错误.");
                var receivedAt = links[1].GetProperty("RevenueUtcMs").GetInt64();
                var pending = new AdEventData { ShowId = "pending", ShowSource = AdShowSource.ProbeFallback };
                using (var first = new AdStatisticsSink(store))
                {
                    var tracker = new AdTracker(first);
                    var snapshot = first.Read(Format);
                    TestAssert.That(snapshot.RecentShows.Single().ShowId == "first" && snapshot.RecentEcpm.Single().Equals(12d),
                        "暂存收入在展示确认前进入统计.");

                    // 补齐第二次确认, 第三次只确认展示, 故意把收益推迟到下一次启动.
                    tracker.Track(AdEventType.ShowSucceeded, Format, early);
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
                    && before[2].Ecpm.Equals(8d) && before[2].RevenueUtcMs == receivedAt && before[2].Source == AdShowSource.Base,
                    "确认顺序、来源、收益到达时间或待结算状态错误.");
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

        /// <summary>版本不匹配或首版必需字段缺失时从空历史开始, 新展示仍可正常写入并恢复.</summary>
        internal static void InvalidSnapshot()
        {
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, Format + ".json");
            try
            {
                // 从正常保存的文件分别制造错误版本、同版本缺字段以及窗口被截断三种情况.
                var store = new AdStatisticsFileStore(directory.FullName);
                var show = new AdEventData { ShowId = "single", ShowSource = AdShowSource.Normal };
                using (var initial = new AdStatisticsSink(store))
                {
                    var tracker = new AdTracker(initial);
                    tracker.Track(AdEventType.ShowSubmitted, Format, show);
                    tracker.Track(AdEventType.ShowSucceeded, Format, show);
                }
                var valid = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException("统计存档缺少对象.");
                var unsupported = valid.DeepClone();
                unsupported["Version"] = 99;
                var incomplete = valid.DeepClone().AsObject();
                incomplete.Remove("RecentShows");
                var truncated = valid.DeepClone();
                truncated["RecentShows"] = new JsonArray();

                // 每次都通过实际文件存储启动, 无效记录不得带入计数或占用新的展示关联.
                foreach (var invalid in new[] { unsupported, incomplete, truncated })
                {
                    File.WriteAllText(path, invalid.ToJsonString());
                    using var sink = new AdStatisticsSink(store);
                    var empty = sink.Read(Format);
                    TestAssert.That(empty.LastShowUtcMs == null && empty.RecentShows.Count == 0 && empty.TodayDisplayed == 0,
                        "无效统计存档被当作当前历史恢复.");
                    var tracker = new AdTracker(sink);
                    tracker.Track(AdEventType.ShowSubmitted, Format, show);
                    tracker.Track(AdEventType.ShowSucceeded, Format, show);
                }

                // 保存后的首版文件可再次读取, 新的确认序号从 1 开始.
                using var restored = new AdStatisticsSink(store);
                TestAssert.That(restored.Read(Format).RecentShows.Single().Order == 1, "重新生成的首版统计存档未正常恢复.");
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
