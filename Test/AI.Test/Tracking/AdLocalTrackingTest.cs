using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LSFramework.Ads.Adapters.Runtime.Tracking.Local;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class AdLocalTrackingTest
    {
        /// <summary>用临时目录反读完整机会, 核对候选快照、真实收入和分卷清理边界.</summary>
        internal static void ReadBack()
        {
            var directory = Directory.CreateTempSubdirectory("AdsTracking-");
            try
            {
                // 放入已过期的自有文件和其他业务文件, 只允许清理前者.
                var old = Path.Combine(directory.FullName, "ads-2000-01-01-0000000000000000001.jsonl");
                var other = Path.Combine(directory.FullName, "other.jsonl");
                File.WriteAllText(old, "old");
                File.WriteAllText(other, "keep");
                var config = new AdFlowConfig(new[] { "base", "target" })
                {
                    Samples = new AdSampleSource
                    {
                        FloorUsd = (_, id) => id == "base" ? null : 12.5,
                        Player = () => new AdPlayerSnapshot
                        {
                            CurrentLevel = 0, ActiveDays = -1, IsPayer = false,
                            TotalPurchaseUsd = double.NaN, DaysSinceLastPurchase = 0
                        }
                    }
                };

                // 先产生完整的展示机会, 退出时不足 20 行也必须写完.
                var presenter = new RecordingAdPresenter();
                var local = new AdJsonLinesSink(directory.FullName);
                using (local)
                using (var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                    TestPrices.First, tracker: new AdTracker(local)))
                {
                    flow.PreloadOnSdkReady();
                    flow.OnAdLoaded(AdFormat.REWARDED, "target");
                    flow.TryShowRewarded("测试版位", null);
                    var session = presenter.Requests.Single();
                    session.OnDisplayed();
                    session.OnRevenuePaid(0.015, "test", "exact");
                    session.OnAdClosed();
                }

                // 用独立 JSON 解析器验证实际文件, 不从内存事件推断写入成功.
                TestAssert.That(local.Dropped == 0 && !File.Exists(old) && File.Exists(other), "分卷清理或落盘失败.");
                var path = directory.GetFiles("ads-*.jsonl").Single().FullName;
                var rows = File.ReadLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                TestAssert.That(rows.Select(row => row.GetProperty("Sequence").GetInt32()).SequenceEqual(Enumerable.Range(1, rows.Length)),
                    "本地事件顺序不连续.");
                // 真实零值与未付费状态保留, 非法计数、金额与不存在的付费日期均为空.
                var input = rows[0].GetProperty("Data").GetProperty("PredictionInput");
                var player = input.GetProperty("Player");
                TestAssert.That(player.GetProperty("CurrentLevel").GetInt32() == 0 && !player.GetProperty("IsPayer").GetBoolean()
                    && player.GetProperty("ActiveDays").ValueKind == JsonValueKind.Null
                    && player.GetProperty("TotalPurchaseUsd").ValueKind == JsonValueKind.Null
                    && player.GetProperty("DaysSinceLastPurchase").ValueKind == JsonValueKind.Null, "玩家数据缺失值处理错误.");
                var tiers = input.GetProperty("Candidates");
                TestAssert.That(tiers[0].GetProperty("FloorUsd").ValueKind == JsonValueKind.Null
                    && Math.Abs(tiers[1].GetProperty("FloorUsd").GetDouble() - 12.5) < 1e-9, "候选底价丢失.");
                var paid = rows.Single(row => row.GetProperty("EventType").GetString() == "RevenuePaid").GetProperty("Data");
                TestAssert.That(Math.Abs(paid.GetProperty("RevenueUsd").GetDouble() - 0.015) < 1e-9 && paid.GetProperty("Placement").GetString() == "测试版位",
                    "本地收益或版位丢失.");

                // 将普通文件作为目录模拟不可写路径, 业务调用不抛错且丢弃数可见.
                var broken = new AdJsonLinesSink(other);
                using (broken)
                    new AdTracker(broken).Track(AdEventType.ShowRequested, AdFormat.INTER);
                TestAssert.That(broken.Dropped == 1, "未报告文件写入失败.");
            }
            finally
            {
                // 仅清理本用例创建的临时目录.
                directory.Delete(true);
            }
        }
    }
}
