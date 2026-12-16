using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Firebase;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class AdLocalTrackingTest
    {
        /// <summary>对比默认出口和明细订阅, 预测只读一次, 普通事件不遍历候选.</summary>
        internal static void SnapshotScope()
        {
            foreach (var detailed in new[] { false, true })
            {
                // 两档在选档前和采用时各观察一次, 无明细订阅时不应查询底价.
                var reads = 0;
                var floors = 0;
                var config = new AdFlowConfig(new[] { "base", "target" })
                {
                    ModelContext = () => new AdModelContext { SessionSeconds = ++reads },
                    Diagnostics = new AdTrackingOptions { FloorUsd = (_, _) => ++floors }
                };
                using var history = new AdStatisticsSink();
                var firebase = FirebaseEventSink.CreateMax((_, _) => { });
                var tracker = detailed ? new AdTracker(history, firebase, new RecordingAdEventSink()) : new AdTracker(history, firebase);
                using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                    TestPrices.First, tracker: tracker);

                // 发单、合并请求和无库存拦截不能额外读宿主或候选.
                flow.PreloadOnSdkReady();
                flow.TryPreloadRewarded();
                flow.TryShowRewarded("empty", null);
                TestAssert.That(reads == 1 && floors == (detailed ? 4 : 0), "普通事件重复读取宿主或候选.");
            }
        }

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
                    Diagnostics = new AdTrackingOptions { FloorUsd = (_, id) => id == "base" ? null : 12.5 },
                    ModelContext = () => new AdModelContext { SessionSeconds = 0, ActiveDays7D = 8, InstallDays = -1 }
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
                // 反读实际宿主字段, 确认零值与非法值分开, 未附加旧版玩家画像.
                var input = rows[0].GetProperty("Data").GetProperty("PredictionInput");
                var context = input.GetProperty("Context");
                TestAssert.That(rows.All(row => row.GetProperty("SchemaVersion").GetInt32() == 2)
                    && context.EnumerateObject().Count() == 8 && context.GetProperty("SessionSeconds").GetInt64() == 0
                    && context.GetProperty("ActiveDays7D").ValueKind == JsonValueKind.Null
                    && context.GetProperty("InstallDays").ValueKind == JsonValueKind.Null, "决策上下文或版本错误.");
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
