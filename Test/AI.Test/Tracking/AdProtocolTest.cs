using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Flow.Show;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class AdProtocolTest
    {
        /// <summary>核对生命周期事件连续编号, 遍历全部事件验证 SDK 只投递七个广告点位.</summary>
        internal static void AllowedEvents()
        {
            // 全部事件从 1 顺序排列, 库存失效紧跟取消重试, 后面的展示和收益事件同样连续.
            var types = Enum.GetValues<AdEventType>();
            TestAssert.That(types[7] == AdEventType.InventoryExpired &&
                types.Select(type => (int)type).SequenceEqual(Enumerable.Range(1, types.Length)), "生命周期事件编号跳号或重复.");

            // 对每个内部事件投递一次, 检查完整的单一 Firebase 出口.
            var names = new List<string>();
            var tracker = new AdTracker(new FirebaseEventSink((name, _) => names.Add(name)));
            var data = new AdEventData
            {
                DecisionId = tracker.NewDecisionId(),
                ShowId = tracker.NewShowId(),
                LoadId = tracker.NewLoadId(),
                RevenueId = tracker.NewRevenueId(),
                RevenueUsd = 0,
                RejectReason = AdRejectReason.NoInventory
            };
            foreach (var type in types)
                tracker.Track(type, AdFormat.REWARDED, data);

            // 正式选档生成同键快照. 两类失败各有一条机会状态, 库存过期和未归属收益只留在内部.
            TestAssert.That(names.SequenceEqual([
                "ls_ad_decision", "ls_ad_snapshot", "ls_ad_request", "ls_ad_load", "ls_ad_load",
                "ls_ad_opportunity", "ls_fail_display", "ls_ad_opportunity", "ls_ad_opportunity",
                "ls_ad_opportunity", "ls_fail_display", "ls_ad_opportunity", "ls_ad_opportunity", "ad_impression"
            ]), "七个自动点位顺序、发送范围或次数错误.");
        }

        /// <summary>各字段只使用声明的来源, 缺失时避免从其他轮次或不同采样时点补值.</summary>
        internal static void EventSources()
        {
            // 模拟异步预测结束前已发出的基准. 即使采集数据中存在当前决策, 加载来源未知仍应省略发单决策键.
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row))));
            var data = new AdEventData
            {
                DecisionId = tracker.NewDecisionId(),
                LoadId = tracker.NewLoadId(),
                ActualTier = AdTier.Base,
                AdUnitId = "base"
            };
            tracker.Track(AdEventType.LoadRequested, AdFormat.INTER, data);
            TestAssert.That(!rows.Single().Data.ContainsKey("decision_id"), "使用当前决策补写了缺失的发单来源.");

            // 决策开始时没有配置模型版本, 读取输入期间配置发生变化. 快照必须使用决策开始时的版本.
            data.DecisionSummary = new AdDecisionSummary();
            data.PredictionInput = new AdDecisionSnapshot { ModelVersion = "later" };
            tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER, data);
            var snapshot = rows.Single(row => row.Name == "ls_ad_snapshot").Data;
            TestAssert.That(Equals(snapshot["model_version"], "UNKNOWN"), "模型版本被后续配置覆盖.");
        }

        /// <summary>在相同的单元配置下组合三种国家输入与两种广告格式, 校验决策协议全字段和缺失值.</summary>
        internal static void StrategyDecisions()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                foreach (var country in new[] { "US", "JP", null })
                {
                    // 最近三笔价格从 8 降至 5.6, 常规为 P5, 按判定价 7 选择 P15.
                    var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
                    var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row))));
                    var data = new AdEventData
                    {
                        DecisionId = tracker.NewDecisionId(),
                        TargetTier = (AdTier)3,
                        PredictedEcpm = 6,
                        SelectionReason = "PriceDecay",
                        DecisionSummary = new AdDecisionSummary
                        {
                            DecisionTimeMs = 1700000000000L,
                            DecisionCountry = country,
                            PolicyVersion = "v1",
                            ConfigVersion = "units-2",
                            IsProbe = true,
                            ReferenceEcpm = 6,
                            LatestEcpm = 5.6,
                            NormalTier = (AdTier)2,
                            ProbeMultiplier = 1.25,
                            ProbeEcpm = 7,
                            ProbeTier = (AdTier)3,
                            SecondEcpm = 6.5,
                            ThirdEcpm = 8,
                            WindowMs = 600000,
                            DecayRate = 0.3,
                            DeclineCount = 2,
                            BaseReady = true,
                            ProbeCount24H = 1,
                            SecondsSinceProbe = 1900,
                            NormalShowsSinceProbe = 3,
                            LastProbeResult = "Fallback"
                        }
                    };

                    // 同一轮先采用目标再收到库存结果, 只能投递一条决策. 价格、档号和布尔值分别核对类型.
                    tracker.Track(AdEventType.DecisionSelected, format, data);
                    tracker.Track(AdEventType.DecisionResolved, format, data);
                    var decision = rows.Single(entry => entry.Name == "ls_ad_decision");
                    var snapshot = rows.Single(entry => entry.Name == "ls_ad_snapshot").Data;
                    TestAssert.That(Equals(snapshot["decision_id"], data.DecisionId) && Equals(snapshot["input_status"], "unavailable"),
                        "无输入的外部事件应保留决策键并标明快照不可用.");
                    var row = decision.Data;
                    TestAssert.That(decision.Name == "ls_ad_decision" && row.Count == 25
                        && Equals(row["decision_country"], country ?? "UNKNOWN") && Equals(row["ad_format"], format.ToString())
                        && Equals(row["decision_id"], data.DecisionId) && Equals(row["decision_time_ms"], 1700000000000L)
                        && Equals(row["policy_version"], "v1") && Equals(row["config_version"], "units-2"),
                        "决策事件重复、国家或版本错误.");
                    TestAssert.That(Equals(row["selection_reason"], "PriceDecay") && Equals(row["is_probe"], 1L)
                        && Equals(row["reference_ecpm"], 6d) && Equals(row["ecpm_lag_1"], 5.6) && Equals(row["probe_ecpm"], 7d)
                        && Equals(row["normal_tier"], 2L) && Equals(row["target_tier"], 3L)
                        && Equals(row["probe_tier"], 3L) && Equals(row["probe_multiplier"], 1.25),
                        "常规档、候选档、采用档或预测价、末价、判定价混用.");
                    TestAssert.That(Equals(row["ecpm_lag_2"], 6.5) && Equals(row["ecpm_lag_3"], 8d)
                        && Equals(row["window_ms"], 600000L) && Equals(row["decay_rate"], 0.3)
                        && Equals(row["decline_count"], 2L) && Equals(row["base_ready"], 1L)
                        && Equals(row["probe_count_24h"], 1L) && Equals(row["seconds_since_probe"], 1900L)
                        && Equals(row["normal_shows_since_probe"], 3L) && Equals(row["last_probe_result"], "Fallback"),
                        "决策时的展示与上探历史丢失.");
                }
            }

            // 冷启动没有可用历史, 无穷值和过长字符串也只省略对应字段, 保留合法零值.
            var cold = new List<IReadOnlyDictionary<string, object>>();
            var stream = new AdTracker(new FirebaseEventSink((name, row) =>
            {
                if (name == "ls_ad_decision")
                    cold.Add(row);
            }));
            stream.Track(AdEventType.DecisionSelected, AdFormat.INTER, new AdEventData
            {
                DecisionId = stream.NewDecisionId(),
                TargetTier = AdTier.Base,
                SelectionReason = "NoHistory",
                DecisionSummary = new AdDecisionSummary
                {
                    DecisionTimeMs = 1700000000100L,
                    DecisionCountry = " ",
                    ProbeCount24H = 0,
                    ProbeEcpm = double.PositiveInfinity,
                    LastProbeResult = new string('x', 101)
                }
            });
            var first = cold.Single();
            TestAssert.That(Equals(first["decision_country"], "UNKNOWN") && Equals(first["probe_count_24h"], 0L)
                && Equals(first["is_probe"], 0L) && !first.ContainsKey("base_ready") && !first.ContainsKey("reference_ecpm")
                && !first.ContainsKey("probe_ecpm") && !first.ContainsKey("last_probe_result"),
                "未知、非法字段或首次上探前的真实零值处理错误.");
        }

        /// <summary>验证上探失败后复用上一轮基准, 按机会串联展示、迟到收益和当前决策.</summary>
        internal static void FallbackOpportunity()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 使用默认出口. 基准来自旧决策, 当前目标加载失败后复用旧库存.
                var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
                var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row))));
                var previous = tracker.NewDecisionId();
                var baseline = tracker.NewLoadId();
                var current = tracker.NewDecisionId();
                var failed = tracker.NewLoadId();
                var request = new AdEventData
                {
                    LoadDecisionId = current,
                    LoadId = failed,
                    AdUnitId = "P15",
                    ActualTier = (AdTier)3,
                    LoadReason = AdLoadReason.Closed,
                    PredictedEcpm = 5.6
                };
                tracker.Track(AdEventType.LoadRequested, format, request);
                request.LoadDurationMs = 87;
                tracker.Track(AdEventType.LoadFailed, format, request);

                // 业务先提出请求, 然后占用旧库存. 在请求阶段还没有任何可关联的加载结果.
                var show = new AdEventData
                {
                    DecisionId = current,
                    ShowId = tracker.NewShowId(),
                    TargetTier = (AdTier)3,
                    Placement = "GameWin",
                    ShowContext = new AdShowContext { LevelId = "07", UnitId = "game", Flag = "daily", RewardType = "magic" }
                };
                tracker.Track(AdEventType.ShowRequested, format, show);
                show.LoadId = baseline;
                show.LoadDecisionId = previous;
                show.AdUnitId = "base";
                show.IsFirstOpportunity = true;
                show.TargetReady = false;
                show.BaseReady = true;
                show.ActualTier = AdTier.Base;
                show.IsFallback = true;
                show.FallbackReason = "LoadFailed";
                tracker.Track(AdEventType.ShowSubmitted, format, show);
                show.ShowWaitMs = 12;
                tracker.Track(AdEventType.ShowSucceeded, format, show);
                tracker.Track(AdEventType.ShowClosed, format, show);

                // 收益在关闭后到达, 未匹配的另一条回调不能重复计收.
                show.RevenueUsd = 0.0052;
                show.RevenueId = tracker.NewRevenueId();
                tracker.Track(AdEventType.RevenuePaid, format, show);
                tracker.Track(AdEventType.RevenueUnmatched, format, show);
                var states = rows.Where(row => row.Name == "ls_ad_opportunity").Select(row => row.Data).ToArray();
                TestAssert.That(states.Select(row => (string)row["show_status"]).SequenceEqual(["requested", "submitted", "displayed", "closed"])
                    && states.Select(row => row["event_id"]).Distinct().Count() == 4
                    && states.All(row => Equals(row["show_id"], show.ShowId) && Equals(row["decision_id"], current)
                        && Equals(row["ad_format"], format.ToString()) && row["status_time_ms"] is long && row.Count <= 25),
                    "展示阶段顺序、事件去重键或机会关联错误.");
                TestAssert.That(!states[0].ContainsKey("ad_unique_id") && states.Skip(1).All(row =>
                    Equals(row["load_decision_id"], previous) && Equals(row["ad_unique_id"], baseline)
                    && Equals(row["actual_tier"], 1L) && Equals(row["target_tier"], 3L)
                    && Equals(row["is_first_opportunity"], 1L) && Equals(row["target_ready"], 0L)
                    && Equals(row["base_ready"], 1L) && Equals(row["is_fallback"], 1L)
                    && Equals(row["fallback_reason"], "LoadFailed")) && Equals(states[2]["show_wait_ms"], 12L)
                    && !states[3].ContainsKey("show_wait_ms"), "跨轮兜底丢失库存来源或重复记录等待时间.");

                // 上探请求使用原预测价格, 最终收益则只对应实际展示的基准库存.
                var paid = rows.Single(row => row.Name == "ad_impression").Data;
                TestAssert.That(Equals(rows[0].Data["predicted_value"], 5.6) && Equals(rows[1].Data["load_duration_ms"], 87L)
                    && Equals(paid["value"], 0.0052) && Equals(paid["ad_unique_id"], baseline)
                    && Equals(paid["show_id"], show.ShowId) && Equals(paid["decision_id"], current) && Equals(paid["load_decision_id"], previous)
                    && Equals(paid["revenue_id"], show.RevenueId) && Equals(paid["flag"], "daily")
                    && paid.ContainsKey("reward_type") == (format == AdFormat.REWARDED), "实际库存收入或激励用途归属错误.");
            }
        }

        /// <summary>核对无库存、全屏忙、格式停用和提交后失败的不同上报时机.</summary>
        internal static void OpportunityFailures()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 每个拦截都有新机会, 只有无库存会额外映射到数据组失败事件.
                var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
                var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row))));
                foreach (var reason in Enum.GetValues<AdRejectReason>())
                {
                    var rejected = new AdEventData { ShowId = tracker.NewShowId(), Placement = "GameWin" };
                    tracker.Track(AdEventType.ShowRequested, format, rejected);
                    rejected.RejectReason = reason;
                    rejected.ShowWaitMs = 0;
                    tracker.Track(AdEventType.ShowRejected, format, rejected);
                    var status = rows.Last().Data;
                    TestAssert.That(Equals(status["show_status"], "rejected") && Equals(status["reject_reason"], reason.ToString())
                        && Equals(status["show_wait_ms"], 0L) && !status.ContainsKey("decision_id")
                        && !status.ContainsKey("ad_unique_id") && !status.ContainsKey("is_first_opportunity"),
                        "拦截阶段伪造了库存或决策标识.");
                }

                // 在真实提交前核对无库存失败, 只有对应的拒绝机会应收到未就绪标记.
                var unavailable = rows.Single(row => row.Name == "ls_fail_display").Data;
                var rejectedInventory = rows.Single(row => row.Name == "ls_ad_opportunity"
                    && Equals(row.Data.GetValueOrDefault("reject_reason"), "NoInventory")).Data;
                TestAssert.That(Equals(unavailable["is_ready"], 0L) && Equals(unavailable["show_id"], rejectedInventory["show_id"])
                    && !unavailable.ContainsKey("ad_unique_id"), "无库存失败未关联到正确的展示机会.");

                // 实际提交后平台拒绝展示. 两个点位共用机会 ID, 只有扩展状态报告等待耗时.
                var failed = new AdEventData
                {
                    ShowId = tracker.NewShowId(),
                    Placement = "GameWin",
                    LoadId = tracker.NewLoadId(),
                    IsFallback = false
                };
                tracker.Track(AdEventType.ShowSubmitted, format, failed);
                failed.ShowWaitMs = 23;
                tracker.Track(AdEventType.ShowFailed, format, failed);
                // 两种格式均由游戏决定是否发送 ls_ad_show, 无库存和提交展示都只能产生 SDK 点位.
                TestAssert.That(rows.All(row => row.Name != "ls_ad_show"), $"{format} 自动发送了游戏事件 ls_ad_show.");
                var failure = rows.Last(row => row.Name == "ls_fail_display").Data;
                var last = rows.Last().Data;
                TestAssert.That(Equals(failure["show_id"], last["show_id"]) && Equals(failure["is_ready"], 1L)
                    && Equals(last["show_status"], "failed") && Equals(last["ad_unique_id"], failed.LoadId)
                    && Equals(last["show_wait_ms"], 23L) && !last.ContainsKey("reject_reason")
                    && !last.ContainsKey("fallback_reason"), "已提交展示失败的关联或等待时间错误.");
            }
        }

        /// <summary>只配置插屏基准单元, 验证 SDK 自动投递全部七个点位且只计收一次.</summary>
        internal static void DirectRevenue()
        {
            // 先触发无库存, 再成功加载并展示同一条插屏.
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var sink = new FirebaseEventSink((name, data) => rows.Add((name, data)));
            var presenter = new RecordingAdPresenter();
            using var clock = new ManualScheduler();
            using var flow = new AdFlow(new AdFlowConfig(interstitialIds: ["base"]), new RecordingAdLoader(),
                presenter, (_, _) => true, scheduler: clock, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            flow.TryShowInterstitial("empty");
            flow.OnAdLoaded(AdFormat.INTER, "base", null, new AdPlatformInfo { ValueUsd = 0.5 });
            flow.TryShowInterstitial("GameWin", context: new AdShowContext
            {
                LevelId = "01", UnitId = "round", Flag = "daily", RewardType = "ignored"
            });
            var session = presenter.Requests.Single();
            session.OnDisplayed();

            // 不传 Diagnostics 或预测模型时, 首次基准决策仍有时间、国家占位和上探标志.
            var decision = rows.Single(row => row.Name == "ls_ad_decision").Data;
            var request = rows.Single(row => row.Name == "ls_ad_request").Data;
            var submitted = rows.Single(row => row.Name == "ls_ad_opportunity" && Equals(row.Data["show_status"], "submitted")).Data;
            TestAssert.That(decision["decision_time_ms"] is long and > 0 && Equals(decision["decision_country"], "UNKNOWN")
                && Equals(decision["is_probe"], 0L) && Equals(decision["decision_id"], request["decision_id"])
                && Equals(submitted["ad_unique_id"], request["ad_unique_id"]) && Equals(submitted["placement"], "GameWin")
                && rows.All(row => row.Name != "ad_impression"), "默认基准决策缺字段或展示前提前计收.");

            // 同一会话重复回调及未归属收益均不能触发第二次直报.
            session.OnRevenuePaid(0.007, "Meta", "exact");
            session.OnRevenuePaid(0.007, "Meta", "exact");
            flow.OnUnmatchedRevenue(AdFormat.INTER, "base", 0.007, "Meta", "exact");
            session.OnAdClosed();
            session.OnAdClosed();

            // 首次请求被拒, 第二次确认展示并关闭一次. 关闭后自然换轮, 自动产生第二条决策.
            var opportunities = rows.Where(row => row.Name == "ls_ad_opportunity").Select(row => row.Data).ToArray();
            TestAssert.That(rows.Select(row => row.Name).ToHashSet().SetEquals(
                    ["ls_ad_decision", "ls_ad_snapshot", "ls_ad_request", "ls_ad_load", "ls_ad_opportunity", "ls_fail_display", "ad_impression"])
                && rows.Count(row => row.Name == "ls_ad_decision") == 2
                && rows.Count(row => row.Name == "ls_ad_snapshot" && Equals(row.Data["input_status"], "skipped")) == 2
                && opportunities.Select(row => (string)row["show_status"]).SequenceEqual(
                    ["requested", "rejected", "requested", "submitted", "displayed", "closed"]),
                "默认单一出口未完整记录两次展示机会和下一轮选档.");
            var paid = rows.Single(row => row.Name == "ad_impression").Data;
            // 同一轮无库存点击和成功展示属于两次机会. 收益沿用后一次的展示标识及原决策.
            var rejected = rows.Single(row => row.Name == "ls_fail_display").Data;
            TestAssert.That(Equals(rejected["decision_id"], request["decision_id"])
                && Equals(rejected["show_id"], opportunities[0]["show_id"]) && Equals(paid["show_id"], opportunities[2]["show_id"])
                && Equals(paid["decision_id"], rejected["decision_id"])
                && !Equals(paid["show_id"], rejected["show_id"])
                && paid["revenue_id"] is string, "展示失败与实际收益的决策或机会归属错误.");
            TestAssert.That(Equals(paid["value"], 0.007) && Equals(paid["currency"], "USD") && Equals(paid["ad_platform"], "AppLovin")
                && Equals(paid["ad_unit_name"], "base") && Equals(paid["ad_format"], "INTER") && Equals(paid["ad_source"], "Meta")
                && Equals(paid["ad_unique_id"], request["ad_unique_id"]) && Equals(paid["flag"], "daily")
                && Equals(paid["level_id"], "01") && Equals(paid["unit_id"], "round") && Equals(paid["placement"], "GameWin")
                && !paid.ContainsKey("reward_type"),
                "直报金额、渠道或对局归属错误.");
        }

        /// <summary>模拟两个独立运行周期, 验证退档和迟到收益保留完整加载标识.</summary>
        internal static void Attribute()
        {
            var ids = new HashSet<string>();
            foreach (var flag in new[] { "normal", "daily" })
            {
                // 相同广告单元及发单顺序, 仅运行实例不同. 用同一出口核对实际展示和迟到收入.
                var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
                var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row))));
                using var clock = new ManualScheduler();
                var presenter = new RecordingAdPresenter();
                var config = new AdFlowConfig(["base", "middle", "high"], rewardedBoundaries: [2]) { LowerOnLoadFailure = true };
                using var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                    _ => Task.FromResult<double?>(7), clock, tracker);

                // 合并预加载, 高档失败两次通知只允许一次退档.
                flow.PreloadOnSdkReady();
                flow.TryPreloadRewarded();
                flow.OnAdLoadFailed(AdFormat.REWARDED, "high");
                flow.OnAdLoadFailed(AdFormat.REWARDED, "high");
                flow.OnAdLoaded(AdFormat.REWARDED, "middle", null, new AdPlatformInfo
                {
                    Network = "Meta", ValueUsd = 0, Precision = "exact",
                    Responses = [new AdNetworkResponse { Network = "Meta Bidding", State = AdResponseState.Loaded, LatencyMs = 0 }]
                });
                var requests = rows.Where(row => row.Name == "ls_ad_request").Select(row => row.Data).ToArray();
                TestAssert.That(requests.Length == 3 && !requests[0].ContainsKey("predicted_value") &&
                    requests.Skip(1).All(row => Equals(row["predicted_value"], 7d)), "请求重复或退档预测价错误.");
                // 高档退至下一档时, 决策仍相同, 真实加载的档位和原因必须更新.
                TestAssert.That(requests.All(row => Equals(row["decision_id"], requests[0]["decision_id"]))
                    && requests.All(row => row["request_time_ms"] is long and > 0 && !row.ContainsKey("parent_load_id"))
                    && requests.Select(row => (long)row["actual_tier"]).SequenceEqual([1L, 3L, 2L])
                    && Equals(requests[2]["load_reason"], "LowerTier"), "退档决策、发单时间或实际档位错误.");
                foreach (var request in requests)
                {
                    var id = (string)request["ad_unique_id"];
                    TestAssert.That(id.StartsWith(tracker.SessionId + "-L", StringComparison.Ordinal) && ids.Add(id),
                        "跨实例加载标识重复或被截断.");
                }
                var actual = requests[2]["ad_unique_id"];
                var loaded = rows.Single(row => row.Name == "ls_ad_load" && Equals(row.Data["ad_unique_id"], actual)).Data;
                TestAssert.That(rows.Count == 7 && rows.Count(row => row.Name == "ls_ad_decision") == 1
                    && rows.Count(row => row.Name == "ls_ad_snapshot") == 1
                    && Equals(loaded["load_duration_ms"], 0L) && Equals(loaded["network_responses"], "03:1:0:")
                    && Equals(loaded["ad_source"], "Meta") && Equals(loaded["value"], 0d), "成功响应、估值或归属错误.");

                // 关闭后已换轮, 旧收益仍应回到原关卡. 未归属收益不借用最近一次展示.
                var context = new AdShowContext { Flag = flag, RewardType = "magic" };
                flow.TryShowRewarded("Booster", null, context: context);
                context.RewardType = "slot";
                flow.TryShowRewarded("Booster", null, context: context);
                var session = presenter.Requests.Single();
                session.OnDisplayed();
                session.OnAdClosed();
                session.OnRevenuePaid(0.01, "Meta", "exact");
                session.OnRevenuePaid(0.01, "Meta", "exact");
                flow.OnUnmatchedRevenue(AdFormat.REWARDED, "middle", 1, "Meta", "exact");
                var paid = rows.Single(row => row.Name == "ad_impression").Data;
                var submitted = rows.Single(row => row.Name == "ls_ad_opportunity" && Equals(row.Data["show_status"], "submitted")).Data;
                TestAssert.That(Equals(paid["ad_unique_id"], actual) && Equals(paid["flag"], flag)
                    && Equals(paid["decision_id"], requests[2]["decision_id"]) && Equals(paid["load_decision_id"], requests[2]["decision_id"])
                    && Equals(paid["show_id"], submitted["show_id"]) && paid["revenue_id"] is string
                    && Equals(paid["reward_type"], "magic") && Equals(paid["value"], 0.01d)
                    && rows.All(row => row.Name != "ls_ad_show") && rows.Count(row => row.Name == "ls_ad_opportunity") == 6,
                    "收益重复或跨轮错配.");
            }
        }

        /// <summary>模拟插屏退避、未就绪、平台失败及同步异常.</summary>
        internal static void Failures()
        {
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var sink = new FirebaseEventSink((name, row) => rows.Add((name, row)));
            using var clock = new ManualScheduler();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(new AdFlowConfig(interstitialIds: ["base"]), new RecordingAdLoader(),
                presenter, (_, _) => true, scheduler: clock, tracker: new AdTracker(sink));

            // 无库存时无法绑定在途请求. 两次真实失败之间插入重复通知, 验证计数与脱敏.
            flow.PreloadOnSdkReady();
            var context = new AdShowContext { LevelId = "007", UnitId = "round", Flag = "daily" };
            flow.TryShowInterstitial("GameWin", context: context);
            flow.OnAdLoadFailed(AdFormat.INTER, "base", "no fill token=secret", errorCode: 204);
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(4));
            var loads = rows.Where(row => row.Name == "ls_ad_load").ToArray();
            // 两次退避后分别重新发单, 父键仅指向紧邻的失败请求. 等待退避的时间不算加载耗时.
            var attempts = rows.Where(row => row.Name == "ls_ad_request").Select(row => row.Data).ToArray();
            TestAssert.That(attempts.Length == 3 && rows.Count(row => row.Name == "ls_ad_snapshot") == 1
                && !attempts[0].ContainsKey("parent_load_id")
                && Equals(attempts[1]["parent_load_id"], attempts[0]["ad_unique_id"])
                && Equals(attempts[2]["parent_load_id"], attempts[1]["ad_unique_id"])
                && Equals(attempts[2]["load_reason"], "Retry")
                && loads.All(row => Equals(row.Data["load_duration_ms"], 0L)), "重试来源或失败耗时错误.");
            TestAssert.That(loads.Length == 2 && Equals(loads[0].Data["message"], "no fill") && Equals(loads[0].Data["code"], 204L)
                && Equals(loads[0].Data["retry_times"], 1L) && Equals(loads[1].Data["retry_times"], 2L)
                && !Equals(loads[0].Data["ad_unique_id"], loads[1].Data["ad_unique_id"]), "重试关联、计数或错误脱敏失败.");

            // 第三次加载成功后展示失败, 重复回调不能再次结算. 补货失败应重新从 1 计数.
            var actual = rows.Last().Data["ad_unique_id"];
            flow.OnAdLoaded(AdFormat.INTER, "base");
            flow.TryShowInterstitial("GameWin", context: context);
            var session = presenter.Requests.Single();
            session.OnAdDisplayFailed(42, "timeout secret", new AdPlatformInfo { Network = "Meta", ValueUsd = 0.02 });
            session.OnAdDisplayFailed();
            flow.TryPreloadInterstitial();
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            TestAssert.That(Equals(rows.Last().Data["retry_times"], 1L), "加载成功未重置失败数.");

            // 再次就绪后模拟 Show 抛错, 只报告已就绪, 不伪造平台错误码.
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            flow.OnAdLoaded(AdFormat.INTER, "base");
            presenter.OnShow = _ => throw new InvalidOperationException("secret");
            flow.TryShowInterstitial("GameWin", context: context);
            var failures = rows.Where(row => row.Name == "ls_fail_display").Select(row => row.Data).ToArray();
            TestAssert.That(failures.Length == 3 && !failures[0].ContainsKey("ad_unique_id") && Equals(failures[0]["is_ready"], 0L)
                && failures.All(row => Equals(row["level_id"], "007") && Equals(row["unit_id"], "round") && Equals(row["flag"], "daily"))
                && Equals(failures[1]["ad_unique_id"], actual) && Equals(failures[1]["value"], 0.02) && Equals(failures[1]["message"], "timeout")
                && Equals(failures[2]["is_ready"], 1L) && !failures[2].ContainsKey("code"), "展示失败类型或业务上下文错误.");
        }

        /// <summary>核对协议示例、空值和超长响应的整条截断.</summary>
        internal static void Encode()
        {
            var rows = new List<IReadOnlyDictionary<string, object>>();
            var tracker = new AdTracker(new FirebaseEventSink((_, row) => rows.Add(row)));
            var failed = new AdNetworkResponse { Network = "Google Bidding", State = AdResponseState.Failed, LatencyMs = 120, ErrorCode = -5001 };
            var data = new AdEventData { AdUnitId = "test", LoadId = tracker.NewLoadId() };

            // 缺失、明确空数组和有响应分别编码, 不丢失末尾空列.
            tracker.Track(AdEventType.LoadFailed, AdFormat.INTER, data);
            data.Responses = [];
            tracker.Track(AdEventType.LoadFailed, AdFormat.INTER, data);
            data.Responses = [failed, new AdNetworkResponse { Network = "Unity Ads", State = AdResponseState.Loaded, LatencyMs = 230 },
                new AdNetworkResponse { Network = "Mintegral", State = AdResponseState.NotAttempted }, default];
            tracker.Track(AdEventType.LoadSucceeded, AdFormat.INTER, data);
            TestAssert.That(!rows[0].ContainsKey("network_response_count") && Equals(rows[1]["network_response_count"], 0L)
                && Equals(rows[2]["network_responses"], "02:2:120:-5001|04:1:230:|05:0::|00:9::"), "响应缺失或编码错误.");

            // 失败字段全部出现时再填满八片, 检查加入整次加载耗时之后的参数上限.
            data.LoadDurationMs = 250;
            data.ConsecutiveFailures = 1;
            data.ErrorCode = -5001;
            data.ErrorMessage = "All attempted networks failed";
            data.Responses = Enumerable.Repeat(failed, 100).ToArray();
            tracker.Track(AdEventType.LoadFailed, AdFormat.INTER, data);
            var parts = rows[3].Where(pair => pair.Key.StartsWith("network_responses", StringComparison.Ordinal)).ToArray();
            TestAssert.That(rows[3].Count == 19 && Equals(rows[3]["load_duration_ms"], 250L)
                && Equals(rows[3]["network_response_count"], 100L)
                && Equals(rows[3]["network_response_truncated"], 1L) && parts.Length == 8 && parts.All(pair =>
                    pair.Value is string { Length: <= 100 } text && text.Split('|').All(record => record == "02:2:120:-5001")),
                "失败响应的分片、耗时或截断字段错误.");

            // 下一次成功加载更换 ID, 允许返回真实零估值, 验证失败字段不会混入成功事件.
            data.LoadId = tracker.NewLoadId();
            data.Network = "Meta";
            data.ValueUsd = 0;
            tracker.Track(AdEventType.LoadSucceeded, AdFormat.INTER, data);
            TestAssert.That(rows[4].Count == 18 && Equals(rows[4]["value"], 0d) && Equals(rows[4]["load_duration_ms"], 250L)
                && rows[4].ContainsKey("network_responses_8") && !rows[4].ContainsKey("retry_times")
                && !rows[4].ContainsKey("message") && !rows[4].ContainsKey("code"), "成功分片携带了失败字段或丢失零估值.");
        }
    }
}
