using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class AdOpportunityTest
    {
        /// <summary>先在美国请求两档, 第二轮日本展示复用美国基准, 第三轮才收到上一轮的激励收入.</summary>
        internal static void CrossCountryRevenue()
        {
            // 使用真实决策和库存流程, 收益与展示的时点刻意分开. 通过同一读取器核对跨地区历史.
            using var history = new AdStatisticsSink();
            var sink = new RecordingAdEventSink();
            var presenter = new RecordingAdPresenter();
            var country = new StrongBox<string>("United States");
            var options = new AdTrackingOptions { ConfigVersion = "units-us", PolicyVersion = "policy-us", ModelVersion = "model-us" };
            var config = new AdFlowConfig(["base", "target"])
            {
                ModelContext = () => new AdModelContext { Country = country.Value },
                Diagnostics = options,
                Statistics = history,
                LowerOnLoadFailure = true
            };
            using var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                TestPrices.First, tracker: new AdTracker(history, sink));
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "target");
            flow.TryShowRewarded("first", null);
            var first = presenter.Requests.Single();
            first.OnDisplayed();
            first.OnRevenuePaid(0.008, "Meta", "exact");

            // 换地区后关闭首条展示. 原基准仍在途, 日本选档沿用上一笔已确认价格并复用美国发单.
            country.Value = "Japan";
            options.ConfigVersion = "units-jp";
            options.PolicyVersion = "policy-jp";
            options.ModelVersion = "model-jp";
            first.OnAdClosed();
            flow.OnAdLoaded(AdFormat.REWARDED, "base");
            flow.OnAdLoadFailed(AdFormat.REWARDED, "target");
            var loaded = sink.Events.Single(row => row.EventType == AdEventType.LoadSucceeded && row.Data.AdUnitId == "base").Data;
            var selected = sink.Events.Last(row => row.EventType == AdEventType.DecisionSelected).Data;
            TestAssert.That(loaded.LoadOrigin.Country == "US" && loaded.LoadOrigin.ConfigVersion == "units-us"
                && selected.PredictionInput.ModelInput.Country == "JP" && selected.PredictionInput.ModelInput.LastEcpm.Equals(8d)
                && selected.PredictionInput.RecentShows.Single().Source == AdShowSource.Normal, "跨国加载或历史错配.");

            // 版位与奖励用途跟随请求冻结. 重复奖励和重复关闭只能各有一个结果, 收益继续等到第三轮.
            var results = new List<AdShowResult>();
            var context = new AdShowContext { Flag = "daily", UnitId = "game-jp", RewardType = "magic" };
            TestAssert.That(flow.TryShowRewarded("Booster", results.Add, context), "未能使用跨轮基准.");
            context.RewardType = "other";
            var second = presenter.Requests.Last();
            second.OnDisplayed();
            second.OnRewardReceived();
            second.OnRewardReceived();
            country.Value = "Brazil";
            options.ConfigVersion = "units-br";
            second.OnAdClosed();
            second.OnAdClosed();
            second.OnRevenuePaid(0.0052, "Meta", "exact");
            second.OnRevenuePaid(0.0052, "Meta", "exact");

            // 此时已换轮, 原回调仍必须绑定第二轮决策、第一轮库存、原版位以及原奖励用途.
            var chain = sink.Events.Where(row => row.Data.Placement == "Booster").ToArray();
            TestAssert.That(results.Single() == AdShowResult.Rewarded && chain.Select(row => row.EventType).SequenceEqual([
                AdEventType.ShowRequested, AdEventType.ShowSubmitted, AdEventType.ShowSucceeded,
                AdEventType.RewardReceived, AdEventType.ShowClosed, AdEventType.RevenuePaid]), "奖励、关闭或收入重复或丢失.");
            TestAssert.That(chain.All(row => row.Data.ShowId == chain[0].Data.ShowId && row.Data.DecisionId == selected.DecisionId
                && row.Data.DecisionOrigin.Country == "JP" && row.Data.DecisionOrigin.ConfigVersion == "units-jp"
                && row.Data.DecisionOrigin.PolicyVersion == "policy-jp" && row.Data.DecisionOrigin.ModelVersion == "model-jp"
                && row.Data.ShowContext?.UnitId == "game-jp" && row.Data.ShowContext?.RewardType == "magic"), "展示归因跨轮变化.");
            TestAssert.That(chain[0].Data.LoadOrigin == null && chain.Skip(1).All(row => row.Data.LoadId == loaded.LoadId
                && row.Data.LoadDecisionId == loaded.DecisionId && row.Data.LoadOrigin == loaded.LoadOrigin
                && row.Data.IsFirstOpportunity == true && row.Data.TargetReady == null && row.Data.BaseReady == true
                && row.Data.FallbackReason == "LoadFailed" && row.Data.ShowSource == AdShowSource.Base), "跨轮兜底来源错误.");
            TestAssert.That(history.Read(AdFormat.REWARDED).RecentShows[0].RevenueUsd.Equals(0.0052)
                && sink.Events.Last(row => row.EventType == AdEventType.DecisionSelected).Data.DecisionOrigin.Country == "BR",
                "迟到收入未结算到原展示或覆盖了新国家.");
        }

        /// <summary>使用真实库存复核路径区分在途、已过期和查询异常, 检查采集没有额外访问平台.</summary>
        internal static void FallbackChecks()
        {
            foreach (var reason in new[] { "InFlightAtShow", "Expired", "ReadinessError", "Ready" })
            {
                // 只有就绪库存允许查询平台, 目标成功时无需复核基准.
                var checks = 0;
                var sink = new RecordingAdEventSink();
                using var flow = new AdFlow(new AdFlowConfig(interstitialIds: ["base", "target"]), new RecordingAdLoader(),
                    new RecordingAdPresenter(), (_, id) =>
                    {
                        checks++;
                        if (id == "base")
                            return true;
                        if (reason == "ReadinessError")
                            throw new InvalidOperationException("模拟库存复核异常.");
                        return reason == "Ready";
                    }, TestPrices.First, tracker: new AdTracker(sink));
                flow.PreloadOnSdkReady();
                flow.OnAdLoaded(AdFormat.INTER, "base");
                if (reason != "InFlightAtShow")
                    flow.OnAdLoaded(AdFormat.INTER, "target");

                // 通过统一展示入口实际占用库存. 查询异常保留未知值, 未检查的基准也不能填零.
                TestAssert.That(flow.TryShowInterstitial("win"), "插屏未使用可用库存.");
                var result = sink.Events.Single(row => row.EventType == AdEventType.ShowSubmitted).Data;
                var target = reason == "Ready";
                TestAssert.That(result.IsFirstOpportunity == true && result.IsFallback == !target
                    && result.TargetReady == (reason == "ReadinessError" ? null : target)
                    && result.BaseReady == (target ? null : true) && result.FallbackReason == (target ? null : reason)
                    && checks == (reason is "Ready" or "InFlightAtShow" ? 1 : 2), $"就绪信息或平台复核次数错误, reason={reason}.");
            }
        }

        /// <summary>覆盖被拦截机会、兜底、同单元跨轮迟到收入和失败终态.</summary>
        internal static void AttributeRevenue()
        {
            // 目标仍在途时先后触发无库存、格式禁用、兜底和全屏忙碌.
            var sink = new RecordingAdEventSink();
            var presenter = new RecordingAdPresenter();
            using var clock = new ManualScheduler();
            using var flow = new AdFlow(new AdFlowConfig(new[] { "base", "target" }), new RecordingAdLoader(),
                presenter, (_, _) => true, TestPrices.First, scheduler: clock, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            flow.TryShowRewarded("empty", null);
            flow.TryShowInterstitial("disabled");
            flow.OnAdLoaded(AdFormat.REWARDED, "base");
            flow.OnAdLoadFailed(AdFormat.REWARDED, "target");
            flow.TryShowRewarded("first", null);
            flow.TryShowRewarded("busy", null);

            // 平台重复反馈只记一次, 奖励没有业务回调也要计数.
            var first = presenter.Requests.Single();
            clock.AdvanceBy(TimeSpan.FromMilliseconds(15));
            first.OnDisplayed();
            first.OnDisplayed();
            first.OnRewardReceived();
            first.OnRewardReceived();
            first.OnAdClosed();

            // 同一单元再次展示时才到达原会话的零收益, 不能把收入算给下一次机会.
            flow.OnAdLoaded(AdFormat.REWARDED, "base");
            flow.TryShowRewarded("second", null);
            first.OnRevenuePaid(0, "network", "exact");
            first.OnRevenuePaid(1, "network", "exact");
            presenter.Requests.Last().OnAdDisplayFailed(123, "模拟详情");
            flow.OnUnmatchedRevenue(AdFormat.REWARDED, "base", 1, "unknown", "exact");

            // 五次机会只有两次提交, 一次成功. 未匹配收入单列, 不进入任何机会.
            var events = sink.Events;
            var offer = events.Single(item => item.EventType == AdEventType.ShowRequested && item.Data.Placement == "first");
            var initial = events.First(item => item.EventType == AdEventType.DecisionSelected).Data;
            TestAssert.That(initial.SelectionReason == "Model" && initial.PredictionInput?.CapturedUtcMs > 0
                && events.Where(item => item.EventType != AdEventType.DecisionSelected)
                    .All(item => item.Data.PredictionInput == null && item.Data.Adopted == null), "决策明细的记录时机错误.");
            TestAssert.That(events.Last(item => item.EventType == AdEventType.DecisionSelected).Data.PredictedEcpm.Equals(1d),
                "新一轮应使用实际预测价格.");
            TestAssert.That(events.Where(item => item.EventType == AdEventType.ShowRequested)
                .Select(item => item.Data.ShowId).Distinct().Count() == 5, "机会分母错误.");
            TestAssert.That(events.Where(item => item.EventType == AdEventType.ShowRejected)
                .Select(item => item.Data.RejectReason).SequenceEqual(new AdRejectReason?[]
                { AdRejectReason.NoInventory, AdRejectReason.FormatDisabled, AdRejectReason.FullScreenBusy }), "拦截分类错误.");
            var shown = events.Single(item => item.EventType == AdEventType.ShowSucceeded).Data;
            var paid = events.Single(item => item.EventType == AdEventType.RevenuePaid).Data;
            var failed = events.Single(item => item.EventType == AdEventType.ShowFailed).Data;
            // 无库存也消耗首次机会. 忙碌和格式禁用未进入库存选择, 正常关闭后的新一轮重新计数.
            var rejected = events.Where(item => item.EventType == AdEventType.ShowRejected).Select(item => item.Data).ToArray();
            TestAssert.That(rejected[0].IsFirstOpportunity == true && rejected[0].BaseReady == false && rejected[0].TargetReady == false
                && rejected.Skip(1).All(row => row.IsFirstOpportunity == null && row.TargetReady == null && row.BaseReady == null)
                && shown.IsFirstOpportunity == false && shown.FallbackReason == "LoadFailed" && failed.IsFirstOpportunity == true,
                "库存复核或首次机会跨轮计数错误.");
            // 旧库存使用时缓存年龄为零, 展示后立即关闭. 收益精度仍属于该库存.
            TestAssert.That(offer.Data.ShowId == shown.ShowId && shown.LoadId != null && shown.CacheDurationMs == 0
                && events.Single(item => item.EventType == AdEventType.ShowClosed).Data.ShowDurationMs == 0
                && paid.Precision == "exact", "本地快照丢失库存或收益信息.");
            TestAssert.That(shown.IsFallback == true && shown.ShowWaitMs == 15 && paid.RevenueUsd == 0
                && paid.ShowId == shown.ShowId && paid.RevenueId != null && paid.LoadId == shown.LoadId
                && paid.DecisionId == shown.DecisionId && paid.LoadId != failed.LoadId, "迟到收益跨轮错配.");
            TestAssert.That(failed.ErrorCode == 123 && events.Count(item => item.EventType == AdEventType.ShowSubmitted) == 2
                && events.Single(item => item.EventType == AdEventType.RewardReceived).Data.ShowId == shown.ShowId
                && events.Single(item => item.EventType == AdEventType.RevenueUnmatched).Data.ShowId == null, "终态重复或归属错误.");
        }
    }
}
