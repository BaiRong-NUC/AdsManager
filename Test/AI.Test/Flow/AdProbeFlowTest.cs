using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Tests.AI.Test.Decision;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdProbeFlowTest
    {
        /// <summary>常规档和候选档的缓存、在途、占用、禁用、退避、耗尽及排队补货都应阻止新上探.</summary>
        internal static void CandidateStock()
        {
            foreach (var id in new[] { "low", "high" })
            foreach (var mode in new[] { "loading", "ready", "reserved", "disabled", "queued", "retry", "exhausted" })
            {
                // 先准备第三笔普通展示需要的另一档, 使 low 与 high 可以独立模拟各种阻塞条件.
                using var clock = new ManualScheduler();
                using var stats = new AdStatisticsSink();
                var events = new RecordingAdEventSink();
                var tracker = new AdTracker(stats, events);
                AdProbePolicyTest.Record(tracker, AdFormat.INTER, 8, 6.5);
                var platform = new RecordingAdLoader();
                var loader = new AdPreloader(new AdInventory(), platform, tracker, clock);
                var options = new AdProbeConfig { Enabled = true, ConfirmAscendingFloors = _ => true };
                var units = new AdUnitConfig(AdFormat.INTER, ["base", "low", "high", "other"], [6.856, 10.1298], options);
                var settings = new AdFlowConfig { Statistics = stats, ModelContext = () => new AdModelContext { Country = "US" } };
                var preload = new AdPreloadFlow(loader, units, (_, _) => true, _ => Task.FromResult<double?>(15), clock, settings);
                preload.TryPreload();
                loader.OnAdLoaded(AdFormat.INTER, "base");
                loader.OnAdLoaded(AdFormat.INTER, "other");

                // 分别设置在途、缓存和已占用状态, 其余场景保留 Idle 并施加额外的发单限制.
                var unit = loader.Inventory.GetOrCreate(AdFormat.INTER, id);
                if (mode is "loading" or "ready" or "reserved")
                    loader.TryPreload(AdFormat.INTER, id);
                if (mode is "ready" or "reserved")
                    loader.OnAdLoaded(AdFormat.INTER, id);
                if (mode == "reserved")
                    unit.TryReserve();
                if (mode == "disabled")
                    unit.Retry.Disable();
                if (mode == "queued")
                    unit.Expiration.Schedule(clock, unit, () => { });
                if (mode is "retry" or "exhausted")
                {
                    // 前两次等待到期后继续登记失败, 第三次失败使目标的本轮重试额度耗尽.
                    for (var attempt = 0; attempt < (mode == "retry" ? 1 : 3); attempt++)
                    {
                        unit.Retry.Schedule(clock, unit, false, null, null, () => { });
                        if (mode == "exhausted")
                            clock.AdvanceBy(TimeSpan.FromSeconds(4));
                    }
                }

                // 确认第三笔后具备连跌条件. 复用已有单元和常规补货均不能记为真实上探.
                var presenter = new RecordingAdPresenter();
                var show = new AdShowFlow(presenter, loader.Events);
                show.TryShow(preload, "GameWin");
                var session = presenter.Requests.Single();
                session.OnDisplayed();
                session.OnRevenuePaid(0.0056, "network", "exact");
                session.OnAdClosed();
                var decision = events.Events.Last(item => item.EventType == AdEventType.DecisionSelected).Data;
                TestAssert.That(decision.SelectionReason == "CandidateUnavailable" && !decision.DecisionSummary.IsProbe &&
                    stats.Read(AdFormat.INTER).Probe.LastStart == null, $"候选状态未阻止上探, id={id}, mode={mode}.");
                preload.Stop();
            }
        }

        /// <summary>主动复核时间和配置, 已绑定会话即使跨过窗口仍按原展示归属.</summary>
        internal static void Lifetime()
        {
            foreach (var mode in new[] { "timer", "clock", "disabled", "rollback" })
            {
                // 首次上探已发单但没有人点击. 各入口遇到失效均须恢复普通备货并保留额度.
                using var scene = new ProbeScenario(AdFormat.INTER);
                scene.CloseThird();
                if (mode == "timer")
                    scene.Clock.AdvanceBy(TimeSpan.FromMinutes(30));
                else if (mode == "disabled")
                    scene.Options.Enabled = false;
                else
                    scene.Offset = mode == "clock" ? 1800000 : -1;
                scene.Flow.OnForeground();
                var state = scene.Stats.Read(AdFormat.INTER).Probe;
                TestAssert.That(state.Result == (mode == "disabled" ? "Disabled" : "Expired") && !state.Pending &&
                    scene.Decision.Data.DecisionSummary.IsProbe == false && scene.HighRequests == 1,
                    $"未消费上探的失效处理错误, mode={mode}.");
            }

            // 到期前一毫秒开始展示, 超过有效期后才确认和关闭. 不允许超时任务抢先换轮.
            using var active = new ProbeScenario(AdFormat.REWARDED);
            active.CloseThird();
            active.Flow.OnAdLoaded(AdFormat.REWARDED, "high");
            active.Clock.AdvanceBy(TimeSpan.FromMilliseconds(1799999));
            TestAssert.That(active.Show(), "到期前未能绑定机会.");
            active.Clock.AdvanceBy(TimeSpan.FromSeconds(2));
            var session = active.Presenter.Requests.Last();
            session.OnDisplayed();
            session.OnAdClosed();
            var history = active.Stats.Read(AdFormat.REWARDED);
            TestAssert.That(history.Probe.Result == "Displayed" && history.RecentShows[0].Source == AdShowSource.Probe,
                "到期回调结束了已经绑定的原会话.");
        }

        /// <summary>确认正式上探只发一个梯度, 同步异常、异步失败和重复通知都直接使用旧基准.</summary>
        internal static void SingleRequest()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            foreach (var lower in new[] { true, false })
            {
                // 第三次关闭切换地区. 其中一组在平台内抛错, 另一组在请求返回后连续报告两次失败.
                using var scene = new ProbeScenario(format, lower);
                var previous = scene.Decision.Data.DecisionId;
                var baseline = scene.Events.Events.Single(item => item.Data.AdUnitId == "base").Data.LoadId;
                scene.Country = "JP";
                if (!lower)
                    scene.Loader.OnRequest = (_, id) =>
                    {
                        if (id == "high")
                            throw new InvalidOperationException("模拟上探同步异常.");
                    };
                scene.CloseThird();
                var selected = scene.Decision.Data;
                if (lower)
                {
                    scene.Flow.OnAdLoadFailed(format, "high", "no fill");
                    scene.Flow.OnAdLoadFailed(format, "high", "no fill");
                }

                // 主动预加载、重试时点、前台恢复均不得补发梯度. 两层出口沿用相同决策和发单时刻.
                scene.Flow.TryPreloadInterstitial();
                scene.Flow.TryPreloadRewarded();
                scene.Clock.AdvanceBy(TimeSpan.FromMinutes(2));
                scene.Flow.OnForeground();
                var request = scene.Rows.Single(row => row.Name == "ls_ad_request" && Equals(row.Data["ad_unit_name"], "high")).Data;
                var summary = scene.Rows.Single(row => row.Name == "ls_ad_decision" && Equals(row.Data["decision_id"], selected.DecisionId)).Data;
                TestAssert.That(scene.Loader.Requests.Select(item => item.AdUnitId).SequenceEqual(["base", "low", "high"]) &&
                    Equals(summary["is_probe"], 1L) && Equals(summary["normal_tier"], 2L) && Equals(summary["target_tier"], 3L) &&
                    Equals(summary["probe_ecpm"], 7d) && Equals(summary["selection_reason"], "PriceDecay") &&
                    Equals(summary["probe_count_24h"], 0L) && Equals(summary["decision_country"], "JP") &&
                    Equals(request["decision_id"], selected.DecisionId) && Equals(request["predicted_value"], 5.6d) &&
                    Equals(request["request_time_ms"], scene.Stats.Read(format).Probe.LastStart), "上探重复发单、退档或记录了错误价格.");

                // 关闭后才收到基准实收. 当前展示归新决策, 实际库存保持原地区和 ID.
                TestAssert.That(scene.Show(), "上探失败后没有尝试已有基准.");
                var fallback = scene.Presenter.Requests.Last();
                fallback.OnDisplayed();
                fallback.OnAdClosed();
                fallback.OnRevenuePaid(0.0052, "network", "exact");
                fallback.OnRevenuePaid(0.0052, "network", "exact");
                var paid = scene.Events.Events.Single(item => item.EventType == AdEventType.RevenuePaid && item.Data.LoadId == baseline).Data;
                var history = scene.Stats.Read(format);
                TestAssert.That(paid.DecisionId == selected.DecisionId && paid.LoadDecisionId == previous && paid.LoadOrigin.Country == "US" &&
                    paid.IsFallback == true && paid.FallbackReason == "LoadFailed" && paid.RevenueUsd.Equals(0.0052d) &&
                    history.RecentShows[0].Source == AdShowSource.ProbeFallback && history.Probe.Result == "Fallback" &&
                    history.Probe.NormalShows == 0 && history.Probe.Starts.Count == 1, "跨轮兜底、结算或恢复计数错误.");
            }
        }

        /// <summary>只有刚关闭的第三笔已结算且已缓存基准复核通过才允许发单.</summary>
        internal static void SkipConditions()
        {
            // 基准仍在途或查询失败时继续常规选档, 不能靠新发基准制造上探条件.
            foreach (var mode in new[] { "pending", "expired", "exception", "unpaid", "disabled" })
            {
                using var scene = new ProbeScenario(AdFormat.INTER);
                if (mode == "expired")
                    scene.Ready = id => id != "base";
                if (mode == "exception")
                    scene.Ready = id => id == "base" ? throw new InvalidOperationException("模拟基准复核异常.") : true;
                if (mode == "disabled")
                    scene.Options.Enabled = false;
                var third = scene.CloseThird(mode != "pending", mode != "unpaid");
                var selected = scene.Decision.Data;

                // 迟到收入和手动预加载都不能重做同一轮决策.
                third.OnRevenuePaid(0.0056, "network", "exact");
                scene.Flow.TryPreloadInterstitial();
                var reason = mode switch { "unpaid" => "PendingRevenue", "disabled" => "Model", _ => "BaseNotReady" };
                TestAssert.That(selected.DecisionSummary.IsProbe == false && selected.SelectionReason == reason &&
                    scene.HighRequests == 0 && scene.Decision.Data.DecisionId == selected.DecisionId &&
                    scene.Stats.Read(AdFormat.INTER).Probe.Starts.Count == 0, $"错误发单或占用次数, mode={mode}.");
            }
        }

        /// <summary>首次机会占用基准后, 迟到的梯度可以按原始发单归属复用, 但不算普通展示.</summary>
        internal static void ReuseLateStock()
        {
            using var scene = new ProbeScenario(AdFormat.INTER);
            scene.CloseThird();
            var probe = scene.Decision.Data.DecisionId;
            var load = scene.Events.Events.Single(item => item.EventType == AdEventType.LoadRequested && item.Data.AdUnitId == "high").Data;

            // 展示时梯度仍在途, 先绑定上一轮 Base. 下一轮模型也选中高档, 只能等待原请求.
            TestAssert.That(scene.Show(), "在途目标未走基准兜底.");
            scene.Price = 7;
            var fallback = scene.Presenter.Requests.Last();
            fallback.OnDisplayed();
            fallback.OnAdClosed();
            scene.Flow.OnAdLoaded(AdFormat.INTER, "high", load.LoadId);
            TestAssert.That(scene.HighRequests == 1 && scene.Show(), "迟到梯度未复用或被重复加载.");

            // 第二个会话使用上轮的异步结果. 这次展示不能提前恢复上探额度.
            var reused = scene.Presenter.Requests.Last();
            reused.OnDisplayed();
            var data = scene.Events.Events.Last(item => item.EventType == AdEventType.ShowSubmitted).Data;
            var history = scene.Stats.Read(AdFormat.INTER);
            TestAssert.That(data.LoadId == load.LoadId && data.LoadDecisionId == probe && data.DecisionId != probe &&
                history.RecentShows[0].Source == AdShowSource.ReusedProbe && history.Probe.NormalShows == 0,
                "复用上探库存被改成新决策发单或计入普通展示.");
        }

        /// <summary>平台复核异常、明确过期以及两档均不可用时各自只消耗一次机会.</summary>
        internal static void Readiness()
        {
            foreach (var mode in new[] { "exception", "expired", "empty" })
            {
                using var scene = new ProbeScenario(AdFormat.REWARDED);
                scene.CloseThird();
                scene.Flow.OnAdLoaded(AdFormat.REWARDED, "high");
                scene.Ready = id => id == "base" ? mode != "empty" : mode == "exception"
                    ? throw new InvalidOperationException("模拟梯度复核异常.") : false;

                // 确认失效时允许基准正常恢复, 上探梯度即使在维护定时器中也不能补发.
                var closes = 0;
                var shown = scene.Show(() => closes++);
                if (shown)
                {
                    var submitted = scene.Events.Events.Last(item => item.EventType == AdEventType.ShowSubmitted).Data;
                    var reason = mode == "exception" ? "ReadinessError" : "Expired";
                    TestAssert.That(submitted.IsFallback == true && submitted.FallbackReason == reason, "梯度复核原因丢失.");
                    scene.Presenter.Requests.Last().OnAdDisplayFailed();
                }
                scene.Clock.AdvanceBy(TimeSpan.Zero);
                var history = scene.Stats.Read(AdFormat.REWARDED).Probe;
                TestAssert.That(shown == (mode != "empty") && closes == 1 && scene.HighRequests == 1 &&
                    history.Result == (shown ? "DisplayFailed" : "NoInventory") && !history.Pending &&
                    scene.Decision.Data.DecisionSummary.IsProbe == false, "首个失败机会未结束或错误补发上探.");
            }
        }
    }
}
