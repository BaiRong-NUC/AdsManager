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
using LSFramework.Ads.Tests.AI.Test.Scheduling;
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
            var sink = new FirebaseEventSink((name, row) =>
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

            // 复用实际输入和原预测价, 仅开启远程快照时无需读取底价.
            TestAssert.That(reads == 2 && floors == 0 && decisions.Count == 2, "扩展点位额外读取了宿主或底价.");
            TestAssert.That(Equals(decisions[0]["decision_country"], "US") && Equals(decisions[1]["decision_country"], "JP")
                && decisions.All(row => Equals(row["policy_version"], "policy-1") && Equals(row["config_version"], "units-2")
                    && Equals(row["reference_ecpm"], 1d) && Equals(row["is_probe"], 0L) && row["decision_time_ms"] is long),
                "常规选档的国家、版本、时刻或参考价错误.");
        }

        /// <summary>在关闭调试文件的两种格式上验证 19 项模型输入与两段库存的远程映射.</summary>
        internal static void CompactSnapshot()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 同一格式连续确认并结算三次, 最新一次是真实零元, 使用独立的来源码检查窗口排序.
                using var history = new AdStatisticsSink();
                var rows = new Dictionary<string, IReadOnlyDictionary<string, object>>();
                var tracker = new AdTracker(history, new FirebaseEventSink((name, row) => rows[name] = row));
                foreach (var price in new[] { 2, 1, 0 })
                {
                    var data = new AdEventData { ShowId = tracker.NewShowId(), ShowSource = (AdShowSource)(price + 1) };
                    tracker.Track(AdEventType.ShowSubmitted, format, data);
                    tracker.Track(AdEventType.ShowSucceeded, format, data);
                    data.RevenueId = tracker.NewRevenueId();
                    data.RevenueUsd = price / 1000d;
                    tracker.Track(AdEventType.RevenuePaid, format, data);
                }

                // 配置 Base 和十个梯度. 在异步模型返回前仅启动 Base, 采用时库存应与预测前不同.
                var units = Enumerable.Range(1, 11).Select(tier => $"unit-{tier}").ToArray();
                var bands = Enumerable.Range(1, 9).Select(tier => (double)tier).ToArray();
                var config = format == AdFormat.INTER
                    ? new AdFlowConfig(interstitialIds: units, interstitialBoundaries: bands)
                    : new AdFlowConfig(rewardedIds: units, rewardedBoundaries: bands);
                config.Statistics = history;
                config.Diagnostics = new AdTrackingOptions { ModelVersion = "model-1" };
                config.ModelContext = () => new AdModelContext
                {
                    Country = "usa", DeviceBrand = "Brand", OsVersion = "14.1", Language = "en",
                    InstallDays = 12, ActiveDays7D = 4, SessionSeconds = 0, TodayPlayTime = 900
                };
                var pending = new TaskCompletionSource<double?>();
                using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                    _ => pending.Task, tracker: tracker);
                flow.PreloadOnSdkReady();
                pending.SetResult(7);

                // 预测前只计入九次历史事件, 两个点位通过决策键恢复国家与格式.
                var row = rows["ls_ad_snapshot"];
                var summary = rows["ls_ad_decision"];
                TestAssert.That(row.Count == 24 && row.All(pair => pair.Key.Length <= 40 && pair.Value is not string { Length: > 100 })
                    && Equals(row["decision_id"], summary["decision_id"]) && Equals(summary["decision_country"], "US")
                    && Equals(summary["ad_format"], format.ToString()) && Equals(row["snapshot_version"], 1L)
                    && Equals(row["model_version"], "model-1") && Equals(row["through_sequence"], 9L)
                    && Equals(row["input_status"], "ready"), "快照字段数量、版本、关联键或截止时点错误.");
                TestAssert.That(Equals(row["device_brand"], "Brand") && Equals(row["os_version"], "14") && Equals(row["language"], "en")
                    && Equals(row["install_days"], 12L) && Equals(row["active_days_7d"], 4L) && Equals(row["session_duration"], 0L)
                    && Equals(row["play_time_today"], 900L), "宿主特征与模型输入不一致.");

                // 核对三笔价格、总体标准差、展示结算与库存顺序. 每个价格的来源均应保留在原位置.
                var shows = ((string)row["recent_shows"]).Split('|');
                TestAssert.That(Equals(row["ecpm_lag_1"], 0d) && Equals(row["ecpm_lag_2"], 1d) && Equals(row["ecpm_lag_3"], 2d)
                    && Equals(row["ecpm_mean_3"], 1d) && Equals(row["ecpm_mean_10"], 1d) && Equals(row["ecpm_std_10"], Math.Sqrt(2d / 3))
                    && row["seconds_since_last_ad"] is double and >= 0 && Equals(row["session_ad_count"], 3L)
                    && Equals(row["today_ad_count"], 3L) && Equals(row["history_ad_count"], 3L)
                    && shows.Length == 3 && shows.Select(entry => entry[entry.IndexOf(',')..]).SequenceEqual([",1,1", ",2,1", ",3,1"])
                    && Equals(row["inventory_state"], "0101010101010101010101|1001010101010101010101"), "价格、展示或库存编码错误.");
            }
        }

        /// <summary>验证发送失败隔离、无统计、输入异常和过长库存的缺失语义.</summary>
        internal static void SnapshotFailures()
        {
            // 用本地出口模拟决策摘要发送抛错, 快照和后续加载仍应送达.
            var snapshots = new List<IReadOnlyDictionary<string, object>>();
            var requests = 0;
            var tracker = new AdTracker(new FirebaseEventSink((name, row) =>
            {
                if (name == "ls_ad_decision")
                    throw new InvalidOperationException("模拟决策发送异常.");
                if (name == "ls_ad_snapshot")
                    snapshots.Add(row);
                if (name == "ls_ad_request")
                    requests++;
            }));
            var config = new AdFlowConfig(interstitialIds: ["base", "target"])
            {
                ModelContext = () => new AdModelContext { DeviceBrand = new string('x', 101) }
            };
            using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                TestPrices.First, tracker: tracker);
            flow.PreloadOnSdkReady();
            var row = snapshots.Single();
            TestAssert.That(requests == 2 && Equals(row["input_status"], "no_statistics") && Equals(row["through_sequence"], 0L)
                && !row.ContainsKey("history_ad_count") && !row.ContainsKey("recent_shows") && !row.ContainsKey("device_brand"),
                "发送异常、过长字段或关闭统计影响了其他快照数据.");

            // 读取宿主抛错时没有真实模型输入. 模型本身抛错时, 之前交付的冷启动输入仍然有效.
            config.ModelContext = () => throw new InvalidOperationException("模拟宿主输入异常.");
            using var invalid = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                TestPrices.First, tracker: tracker);
            using var history = new AdStatisticsSink();
            config.ModelContext = null;
            config.Statistics = history;
            using var failed = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                _ => throw new InvalidOperationException("模拟预测失败."), tracker: tracker);
            TestAssert.That(Equals(snapshots[1]["input_status"], "input_error") && !snapshots[1].ContainsKey("language")
                && Equals(snapshots[2]["input_status"], "ready") && Equals(snapshots[2]["recent_shows"], "none")
                && Equals(snapshots[2]["history_ad_count"], 0L), "读取异常和模型异常混用或冷启动零值缺失.");

            // 25 档需 101 个字符, 整体省略库存后仍保留跳过推理的快照.
            var many = new AdFlowConfig(interstitialIds: Enumerable.Range(1, 25).Select(tier => $"id-{tier}").ToArray());
            using var skipped = new AdFlow(many, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                TestPrices.First, tracker: tracker);
            TestAssert.That(Equals(snapshots[3]["input_status"], "skipped") && !snapshots[3].ContainsKey("inventory_state"),
                "分界无效仍推理或发送了残缺库存.");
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
            IReadOnlyDictionary<string, object> snapshot = null;
            var tracker = new AdTracker(history, events, new FirebaseEventSink((name, row) =>
            {
                if (name == "ls_ad_snapshot")
                    snapshot = row;
            }));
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
            TestAssert.That(Equals(snapshot["through_sequence"], 2L) && Equals(snapshot["model_version"], "m1")
                && !snapshot.ContainsKey("ecpm_lag_1") && ((string)snapshot["recent_shows"]).EndsWith(",2,0", StringComparison.Ordinal),
                "远程快照混入迟到收益或采用时的新版本.");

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
                var firebase = new FirebaseEventSink((_, _) => { });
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

                // 让基准在前台复核时过期, 随后展示有效梯度. 退出时不足 20 行也必须写完.
                using var clock = new ManualScheduler();
                var presenter = new RecordingAdPresenter();
                var local = new AdJsonLinesSink(directory.FullName);
                var snapshots = new List<IReadOnlyDictionary<string, object>>();
                var firebase = new FirebaseEventSink((name, row) =>
                {
                    if (name == "ls_ad_snapshot")
                        snapshots.Add(row);
                });
                using (local)
                using (var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, id) => id == "target",
                    TestPrices.First, clock, new AdTracker(history, local, firebase)))
                {
                    flow.PreloadOnSdkReady();
                    flow.OnAdLoaded(AdFormat.REWARDED, "base");
                    flow.OnForeground();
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
                var rows = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                TestAssert.That(rows.Select(row => row.GetProperty("Sequence").GetInt32()).SequenceEqual(Enumerable.Range(1, rows.Length)),
                    "本地事件顺序不连续.");

                // 事件类型写入名称, 编号重新排列后库存失效与展示请求仍能独立识别.
                var expired = rows.Single(row => row.GetProperty("EventType").GetString() == nameof(AdEventType.InventoryExpired));
                var requested = rows.Single(row => row.GetProperty("EventType").GetString() == nameof(AdEventType.ShowRequested));
                TestAssert.That(expired.GetProperty("Data").GetProperty("AdUnitId").GetString() == "base" &&
                    expired.GetProperty("Sequence").GetInt64() < requested.GetProperty("Sequence").GetInt64(),
                    "库存失效与后续展示机会的名称、单元或顺序错误.");

                // 校验每条事件的首版协议. 正式选档的两份候选快照分别读取, 模型输入只取预测前时点.
                TestAssert.That(AdEvent.SchemaVersion == 1 && rows.All(row => row.GetProperty("SchemaVersion").GetInt32() == AdEvent.SchemaVersion),
                    "本地 JSONL 必须写入整数 SchemaVersion=1.");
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
                TestAssert.That(snapshots.Count == 2 && Equals(snapshots[0]["decision_id"], decisionId)
                    && Equals(snapshots[1]["decision_id"], later.GetProperty("DecisionId").GetString())
                    && Equals(snapshots[1]["ecpm_lag_1"], 15d), "调试分卷和自动快照的决策标识或结算历史不一致.");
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
