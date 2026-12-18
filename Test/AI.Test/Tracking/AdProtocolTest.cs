using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
        /// <summary>遍历内部事件, 验证只有约定事件离开 SDK, 并保留激励未就绪口径.</summary>
        internal static void AllowedEvents()
        {
            var names = new List<string>();
            var tracker = new AdTracker(FirebaseEventSink.CreateMax((name, _) => names.Add(name)));

            // 同一份内部快照逐项投递, 决策、奖励、环境及重试等信息不得单独外发.
            var data = new AdEventData { RevenueUsd = 0, RejectReason = AdRejectReason.NoInventory };
            foreach (var type in Enum.GetValues<AdEventType>())
                tracker.Track(type, AdFormat.REWARDED, data);
            TestAssert.That(names.Count == 8 && names.Count(name => name == "ls_ad_show") == 2 &&
                names.ToHashSet().SetEquals(["ls_ad_request", "ls_ad_load", "ls_ad_show", "ls_fail_display", "ad_impression"]),
                "远程事件集合或激励展示次数错误.");
        }

        /// <summary>用内存出口验证四点位共用投递方法, 只对已归属收益计收一次.</summary>
        internal static void DirectRevenue()
        {
            // 先触发无库存, 再成功加载并展示同一条插屏.
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var sink = FirebaseEventSink.CreateMax((name, data) => rows.Add((name, data)));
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
            TestAssert.That(rows.Select(row => row.Name).SequenceEqual(new[] { "ls_ad_request", "ls_fail_display", "ls_ad_load", "ls_ad_show" })
                && Equals(rows.Last().Data["is_ready"], 1L) && Equals(rows.Last().Data["placement"], "GameWin"),
                "展示或加载估值提前计收.");

            // 同一会话重复回调及未归属收益均不能触发第二次直报.
            session.OnRevenuePaid(0.007, "Meta", "exact");
            session.OnRevenuePaid(0.007, "Meta", "exact");
            flow.OnUnmatchedRevenue(AdFormat.INTER, "base", 0.007, "Meta", "exact");
            var paid = rows.Single(row => row.Name == "ad_impression").Data;
            // 同一轮无库存点击和成功展示属于两次机会. 收益沿用后一次的展示标识及原决策.
            var rejected = rows.Single(row => row.Name == "ls_fail_display").Data;
            TestAssert.That(Equals(rejected["decision_id"], rows[0].Data["decision_id"])
                && Equals(paid["decision_id"], rejected["decision_id"])
                && !Equals(paid["show_id"], rejected["show_id"])
                && paid["revenue_id"] is string, "展示失败与实际收益的决策或机会归属错误.");
            TestAssert.That(Equals(paid["value"], 0.007) && Equals(paid["currency"], "USD") && Equals(paid["ad_platform"], "AppLovin")
                && Equals(paid["ad_unit_name"], "base") && Equals(paid["ad_format"], "INTER") && Equals(paid["ad_source"], "Meta")
                && Equals(paid["ad_unique_id"], rows[0].Data["ad_unique_id"]) && Equals(paid["flag"], "daily")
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
                // 相同广告单元及发单顺序, 仅实例不同. 只记录交给游戏的两类参数.
                var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
                var extras = new List<IReadOnlyDictionary<string, object>>();
                var tracker = new AdTracker(new FirebaseEventSink((name, row) => rows.Add((name, row)),
                    (_, extra) => extras.Add(extra)));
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
                TestAssert.That(rows.Count == 5 && rows[4].Name == "ls_ad_load" && Equals(rows[4].Data["ad_unique_id"], actual)
                    && Equals(rows[4].Data["load_duration_ms"], 0L)
                    && Equals(rows[4].Data["network_responses"], "03:1:0:") && Equals(rows[4].Data["ad_source"], "Meta")
                    && Equals(rows[4].Data["value"], 0d), "成功响应、估值或归属错误.");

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
                TestAssert.That(extras.Count == 2 && Equals(extras[0]["ad_unique_id"], actual) && Equals(extras[0]["flag"], flag)
                    && Equals(extras[0]["decision_id"], requests[2]["decision_id"])
                    && extras[0]["show_id"] is string && extras[0]["revenue_id"] is string
                    && Equals(extras[0]["reward_type"], "magic")
                    && extras[1].Count == 0 && rows.Count(row => row.Name == "ls_ad_show") == 1
                    && rows.All(row => row.Name is "ls_ad_request" or "ls_ad_load" or "ls_ad_show"), "收益重复或跨轮错配.");
            }
        }

        /// <summary>模拟插屏退避、未就绪、平台失败及同步异常.</summary>
        internal static void Failures()
        {
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var sink = new FirebaseEventSink((name, row) => rows.Add((name, row)), (_, _) => { });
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
            TestAssert.That(attempts.Length == 3 && !attempts[0].ContainsKey("parent_load_id")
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
            var tracker = new AdTracker(new FirebaseEventSink((_, row) => rows.Add(row), (_, _) => { }));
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

            // 超过八片时保留总数, 每片仍可独立解码.
            data.Responses = Enumerable.Repeat(failed, 100).ToArray();
            tracker.Track(AdEventType.LoadFailed, AdFormat.INTER, data);
            var parts = rows[3].Where(pair => pair.Key.StartsWith("network_responses", StringComparison.Ordinal)).ToArray();
            TestAssert.That(rows[3].Count <= 25 && Equals(rows[3]["network_response_count"], 100L)
                && Equals(rows[3]["network_response_truncated"], 1L) && parts.Length == 8 && parts.All(pair =>
                    pair.Value is string text && text.Length <= 100 && text.Split('|').All(record => record == "02:2:120:-5001")), "响应截断错误.");
        }
    }
}
