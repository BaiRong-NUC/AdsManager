using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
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
        /// <summary>从两种格式的首轮选档开始, 核对自动上报与完整候选订阅相互独立.</summary>
        internal static void StrategyScope()
        {
            // 使用默认点位配置. 宿主每次返回不同国家, 重复读取或跨格式覆盖都会改变结果.
            var reads = 0;
            var floors = 0;
            var config = new AdFlowConfig(["rv-base", "rv-target"], ["inter-base", "inter-target"])
            {
                ModelContext = () => new AdModelContext { Country = ++reads == 1 ? " United States " : "jp" },
                Diagnostics = new AdTrackingOptions
                {
                    PolicyVersion = "policy-1",
                    ConfigVersion = "units-2",
                    FloorUsd = (_, _) => ++floors
                }
            };
            var decisions = new List<IReadOnlyDictionary<string, object>>();
            var sink = FirebaseEventSink.CreateMax((name, row) =>
            {
                if (name == "ls_ad_decision")
                    decisions.Add(row);
            });

            // 启动时每种格式各选档一次, 随后的加载反馈和重复预加载都不产生新决策.
            using var flow = new AdFlow(
                config,
                new RecordingAdLoader(),
                new RecordingAdPresenter(),
                (_, _) => true,
                TestPrices.First,
                tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "rv-target");
            flow.TryPreloadInterstitial();

            // 复用实际输入和原预测价, 扩展点位本身不触发候选遍历.
            TestAssert.That(reads == 2 && floors == 0 && decisions.Count == 2, "扩展点位额外读取了宿主或候选.");
            TestAssert.That(Equals(decisions[0]["decision_country"], "US") && Equals(decisions[1]["decision_country"], "JP")
                && decisions.All(row => Equals(row["policy_version"], "policy-1") && Equals(row["config_version"], "units-2")
                    && Equals(row["reference_ecpm"], 1d) && Equals(row["is_probe"], 0L) && row["decision_time_ms"] is long),
                "常规选档的国家、版本、时刻或参考价错误.");
        }

        /// <summary>通过模型、决策和明细三个入口检查同一宿主值, 覆盖跨地区名称和未知输入.</summary>
        internal static void CountryInputs()
        {
            foreach (var (country, expected) in new[]
            {
                (" United States ", "US"), ("usa", "US"), ("us", "US"), ("日本", "JP"),
                ("United Kingdom", "GB"), ("South Korea", "KR"), ("Côte d’Ivoire", "CI"), ("Brazil", "BR"),
                ("ZZ", "UNKNOWN"), ("fr-CA", "UNKNOWN"), ("  ", "UNKNOWN"), (null, "UNKNOWN")
            })
            {
                // 每次读取都改变会话时长, 第二次读取将与实际传给模型的输入不一致.
                var reads = 0;
                var events = new RecordingAdEventSink();
                var config = new AdFlowConfig(interstitialIds: ["base", "target"])
                {
                    ModelContext = () => new AdModelContext { Country = country, Language = "en", SessionSeconds = ++reads }
                };
                AdTierModelInput actual = null;
                using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                    features => TestPrices.First(actual = features), tracker: new AdTracker(events));

                // 首次选档只产生一条决策, 采用快照只记录采用时的状态.
                var data = events.Events.Single().Data;
                TestAssert.That(reads == 1 && actual.Country == expected && data.DecisionSummary.DecisionCountry == expected
                    && data.PredictionInput.Context?.Country == expected && ReferenceEquals(actual, data.PredictionInput.ModelInput)
                    && actual.HistoryAdCount == null && data.PredictionInput.RecentShows == null && data.Adopted.ModelInput == null,
                    $"地区映射或模型输入快照不一致, country={country}.");
            }
        }

        /// <summary>在异步推理期间结算前一笔展示并更换配置, 检查截止序号和两份快照.</summary>
        internal static void FreezePrediction()
        {
            // 预先记录一笔待结算插屏, 明细要保留这一笔, 已结算价格仍为空.
            using var history = new AdStatisticsSink();
            var events = new RecordingAdEventSink();
            var tracker = new AdTracker(history, events);
            var show = new AdEventData { ShowId = tracker.NewShowId(), ShowSource = AdShowSource.Normal };
            tracker.Track(AdEventType.ShowSubmitted, AdFormat.INTER, show);
            tracker.Track(AdEventType.ShowSucceeded, AdFormat.INTER, show);
            var pending = new TaskCompletionSource<double?>();
            var config = new AdFlowConfig(interstitialIds: ["base", "target"])
            {
                Statistics = history,
                ModelContext = () => new AdModelContext { Country = "United States", OsVersion = "14.2" },
                Diagnostics = new AdTrackingOptions { ConfigVersion = "before", PolicyVersion = "one", ModelVersion = "m1" }
            };
            using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                _ => pending.Task, tracker: tracker);

            // 模型已收到输入. 等待时发生的收入和新版本只能在之后的观测中出现.
            show.RevenueId = tracker.NewRevenueId();
            show.RevenueUsd = 0.009;
            tracker.Track(AdEventType.RevenuePaid, AdFormat.INTER, show);
            config.Diagnostics.ConfigVersion = "after";
            config.Diagnostics.PolicyVersion = "two";
            config.Diagnostics.ModelVersion = "m2";
            pending.SetResult(9);
            var data = events.Events.Single(row => row.EventType == AdEventType.DecisionSelected).Data;
            var before = data.PredictionInput;
            var after = data.Adopted;
            TestAssert.That(before.ThroughSequence == 2 && before.ModelInput.LastEcpm == null && before.ModelInput.SessionAdCount == 1
                && before.ModelInput.OsVersion == "14" && before.ModelInput.Country == "US" && before.ModelVersion == "m1"
                && before.PolicyVersion == "one" && before.ConfigVersion == "before" && data.DecisionSummary.ConfigVersion == "before",
                "采用时的收益或版本覆盖了预测输入.");

            // 返回给单个订阅者的数组可以更改, 已保存快照和读取器内部历史必须相互独立.
            before.RecentShows[0] = default;
            TestAssert.That(before.RecentShows.Single().ShowId == show.ShowId && !before.RecentShows[0].IsSettled
                && history.Read(AdFormat.INTER).RecentShows.Single().IsSettled && after.ThroughSequence == 3
                && after.ConfigVersion == "after" && after.ModelVersion == "m2" && after.PolicyVersion == "two"
                && after.ModelInput == null && after.RecentShows == null, "预测前展示历史被改写或采用快照缺失.");
        }

        /// <summary>接收器重入选档时, 正在排队的收益不能被计入已可见的历史范围.</summary>
        internal static void QueuedRevenueCutoff()
        {
            // 先确认展示. 关闭事件开始分发时, 本地历史中这笔展示仍待结算.
            using var history = new AdStatisticsSink();
            var events = new RecordingAdEventSink();
            var tracker = new AdTracker(history, events);
            var show = new AdEventData { ShowId = tracker.NewShowId() };
            tracker.Track(AdEventType.ShowSubmitted, AdFormat.INTER, show);
            tracker.Track(AdEventType.ShowSucceeded, AdFormat.INTER, show);
            var config = new AdFlowConfig(interstitialIds: ["base", "target"]) { Statistics = history };
            events.OnTrack = item =>
            {
                if (item.EventType != AdEventType.ShowClosed)
                    return;

                // 收益已拿到序号 4, 但要等当前关闭回调结束才能更新统计. 在此期间立即触发下一次预测.
                var paid = item.Data;
                paid.RevenueId = tracker.NewRevenueId();
                paid.RevenueUsd = 0.006;
                tracker.Track(AdEventType.RevenuePaid, AdFormat.INTER, paid);
                using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                    TestPrices.First, tracker: tracker);
            };
            tracker.Track(AdEventType.ShowClosed, AdFormat.INTER, show);

            // 决策事件排在收益之后, 但两次观测都应截止到序号 3, 只有随后读取的统计才能看到结算结果.
            var decision = events.Events.Single(item => item.EventType == AdEventType.DecisionSelected);
            TestAssert.That(decision.Sequence == 5 && decision.Data.PredictionInput.ThroughSequence == 3
                && decision.Data.Adopted.ThroughSequence == 3 && decision.Data.PredictionInput.ModelInput.LastEcpm == null
                && history.Read(AdFormat.INTER).Paid == 1, "排队中的迟到收益被误记为预测时已经可见.");
        }

        /// <summary>异步等待时基准被平台永久拒绝, 采用时应区分空闲和可发单.</summary>
        internal static void DisabledCandidate()
        {
            // 先启动没有预测结果的异步备货, 基准在首份快照中仍可申请.
            var pending = new TaskCompletionSource<double?>();
            var events = new RecordingAdEventSink();
            using var flow = new AdFlow(new AdFlowConfig(["base", "target"]), new RecordingAdLoader(),
                new RecordingAdPresenter(), (_, _) => true, _ => pending.Task, tracker: new AdTracker(events));
            flow.PreloadOnSdkReady();
            flow.OnAdLoadFailed(AdFormat.REWARDED, "base", canRetry: false);

            // 失败后单元恢复 Idle, 但配置错误已经禁止再次发单.
            pending.SetResult(1);
            var decision = events.Events.Single(row => row.EventType == AdEventType.DecisionSelected).Data;
            var baseline = decision.Adopted.Candidates[0];
            TestAssert.That(decision.PredictionInput.Candidates[0].CanRequest && baseline.State == "Idle"
                && baseline.IsDisabled && !baseline.CanRequest && !baseline.IsRetrying, "禁用的空闲单元被误判为可请求.");
        }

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
                // 同一目录放入已过期分卷、当天其他运行的分卷和业务文件, 只有过期分卷应该被回收.
                var old = Path.Combine(directory.FullName, "ads-2000-01-01-0000000000000000001.jsonl");
                var previous = Path.Combine(directory.FullName, $"ads-{DateTime.UtcNow:yyyy-MM-dd}-0000000000000000001.jsonl");
                var other = Path.Combine(directory.FullName, "other.jsonl");
                File.WriteAllText(old, "old");
                File.WriteAllText(previous, "previous");
                File.WriteAllText(other, "keep");
                using var history = new AdStatisticsSink();
                var config = new AdFlowConfig(new[] { "base", "target" })
                {
                    Statistics = history,
                    Diagnostics = new AdTrackingOptions { FloorUsd = (_, id) => id == "base" ? null : 12.5 },
                    ModelContext = () => new AdModelContext { SessionSeconds = 0, ActiveDays7D = 8, InstallDays = -1 }
                };

                // 先产生完整的展示机会, 退出时不足 20 行也必须写完.
                var presenter = new RecordingAdPresenter();
                var local = new AdJsonLinesSink(directory.FullName);
                var training = new RecordingAdEventSink();
                using (local)
                using (var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                    TestPrices.First, tracker: new AdTracker(history, local, training)))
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
                TestAssert.That(local.Dropped == 0 && !File.Exists(old) && File.ReadAllText(previous) == "previous"
                    && File.Exists(other), "分卷清理、运行隔离或落盘失败.");
                var path = directory.GetFiles("ads-*.jsonl").Single(file => file.FullName != previous).FullName;
                var lines = File.ReadAllLines(path);
                TestAssert.That(lines.SequenceEqual(training.Events.Select(AdJsonLinesSink.Serialize)),
                    "本地 JSONL 和训练事件的序列化字段或去重键不一致.");
                var rows = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                TestAssert.That(rows.Select(row => row.GetProperty("Sequence").GetInt32()).SequenceEqual(Enumerable.Range(1, rows.Length)),
                    "本地事件顺序不连续.");

                // 校验每条事件的首版协议. 正式选档的两份候选快照分别读取, 模型输入只取预测前时点.
                TestAssert.That(AdEvent.SchemaVersion == 1 && rows.All(row => row.GetProperty("SchemaVersion").GetInt32() == AdEvent.SchemaVersion),
                    "本地 JSONL 与训练出口必须统一写入整数 SchemaVersion=1.");
                var decision = rows[0].GetProperty("Data");
                var input = decision.GetProperty("PredictionInput");
                var adopted = decision.GetProperty("Adopted");
                TestAssert.That(adopted.GetProperty("Candidates").GetArrayLength() == 2
                    && adopted.GetProperty("ModelInput").ValueKind == JsonValueKind.Null, "采用时快照缺失或混入预测前输入.");

                // 反读实际宿主字段, 确认真实零值与非法值分开.
                var context = input.GetProperty("Context");
                var features = input.GetProperty("ModelInput");
                TestAssert.That(features.EnumerateObject().Count() == 19 && features.GetProperty("Country").GetString() == "UNKNOWN"
                    && features.GetProperty("Format").GetInt32() == (int)AdFormat.REWARDED
                    && features.GetProperty("SessionSeconds").GetInt64() == 0 && features.GetProperty("HistoryAdCount").GetInt64() == 0,
                    "落盘的模型输入缺字段或初始计数错误.");
                TestAssert.That(context.EnumerateObject().Count() == 8 && context.GetProperty("SessionSeconds").GetInt64() == 0
                    && context.GetProperty("ActiveDays7D").ValueKind == JsonValueKind.Null
                    && context.GetProperty("InstallDays").ValueKind == JsonValueKind.Null, "决策上下文字段错误.");
                var tiers = input.GetProperty("Candidates");
                TestAssert.That(tiers[0].GetProperty("FloorUsd").ValueKind == JsonValueKind.Null
                    && Math.Abs(tiers[1].GetProperty("FloorUsd").GetDouble() - 12.5) < 1e-9, "候选底价丢失.");
                var paid = rows.Single(row => row.GetProperty("EventType").GetString() == "RevenuePaid").GetProperty("Data");
                TestAssert.That(Math.Abs(paid.GetProperty("RevenueUsd").GetDouble() - 0.015) < 1e-9 && paid.GetProperty("Placement").GetString() == "测试版位",
                    "本地收益或版位丢失.");

                // 第二轮只能看到首轮已结算的那一笔. 通过实际写出的决策键关联展示和发单两份来源.
                var later = rows.Last(row => row.GetProperty("EventType").GetString() == "DecisionSelected").GetProperty("Data");
                var recent = later.GetProperty("PredictionInput").GetProperty("RecentShows");
                var decisionId = decision.GetProperty("DecisionId").GetString();
                TestAssert.That(recent.GetArrayLength() == 1 && recent[0].GetProperty("ShowId").GetString() == paid.GetProperty("ShowId").GetString()
                    && paid.GetProperty("DecisionOrigin").GetProperty("Id").GetString() == decisionId
                    && paid.GetProperty("LoadOrigin").GetProperty("Id").GetString() == decisionId, "跨事件来源关联缺失.");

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
