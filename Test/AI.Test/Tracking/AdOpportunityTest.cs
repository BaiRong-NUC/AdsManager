using System;
using System.Linq;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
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
            var candidates = offer.Data.Sample?.Candidates ?? throw new InvalidOperationException("缺少机会库存.");
            // 云端不再拆分样本, 本地仍须按冻结时区还原机会时间和原始决策依据.
            var sample = offer.Data.Sample.Value;
            var local = DateTimeOffset.FromUnixTimeMilliseconds(sample.CapturedUtcMs).ToOffset(TimeSpan.FromMinutes(sample.OffsetMinutes));
            var initial = events.First(item => item.EventType == AdEventType.DecisionSelected).Data.PredictionInput;
            TestAssert.That(sample.LocalHour == local.Hour && sample.DayOfWeek == (int)local.DayOfWeek && sample.SessionDurationMs == 0
                && initial?.SelectionReason == "Model" && initial.Value.LastEcpm == null, "首轮样本时间或历史价格错误.");
            TestAssert.That(candidates[0].State == "Ready" && candidates[1].IsRetrying && candidates[1].FloorUsd == null,
                "展示前库存、退避或未知底价未保留.");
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
            // 旧库存使用时缓存年龄为零, 展示后立即关闭. 收益精度仍属于该库存.
            TestAssert.That(candidates[0].Tier == 1 && candidates[0].LoadId == shown.LoadId && candidates[0].CacheAgeMs == 0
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
