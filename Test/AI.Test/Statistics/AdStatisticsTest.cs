using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using LSFramework.Ads.Adapters.Runtime.Statistics;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Features;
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
                TestAssert.That(result.Paid == 5 && result.LastShowUtcMs == 42 && result.RecentEcpm.Count == 0, "旧统计迁移错误.");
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
