using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>用内存 MAX 静态回调检验 SDK 的格式订阅与会话归属.</summary>
    internal static class MaxCallbackTest
    {
        /// <summary>逐个启用插屏和激励, 核对单元匹配、原会话绑定及退出解绑.</summary>
        internal static void SingleFormat()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 模拟生命周期已经放行首载. 每次只配置一种格式, 另一种应当没有任何订阅.
                var interstitial = format == AdFormat.INTER;
                var unit = interstitial ? "sdk-inter" : "sdk-reward";
                var config = interstitial ? new AdFlowConfig(interstitialIds: [unit]) : new AdFlowConfig(rewardedIds: [unit]);
                var callbacks = interstitial ? MaxSdkCallbacks.Interstitial : MaxSdkCallbacks.Rewarded;
                var other = interstitial ? MaxSdkCallbacks.Rewarded : MaxSdkCallbacks.Interstitial;
                var sink = new RecordingAdEventSink();
                var platform = new MaxFullScreenPlatform(() => Task.CompletedTask);
                using var flow = new AdFlow(config, platform, platform, platform.IsReady, tracker: new AdTracker(sink));
                platform.Bind(flow);
                flow.PreloadOnSdkReady();
                TestAssert.That(other.IsEmpty && !callbacks.IsEmpty && MaxSdk.LoadedUnit == unit,
                    "停用格式被绑定或已初始化的 MAX 未触发首轮加载.");

                // 回放同一格式下单元标识不匹配的加载、失败和收益, 验证库存和收入归属.
                var channelError = new MaxSdkBase.ErrorInfo
                {
                    Code = MaxSdkBase.ErrorCode.InvalidAdUnitId,
                    Message = "invalid unit"
                };
                var waterfall = new MaxSdkBase.WaterfallInfo();
                waterfall.NetworkResponses.Add(new MaxSdkBase.NetworkResponse
                {
                    MediatedNetwork = new MaxSdkBase.MediatedNetworkInfo { Name = "Other" },
                    AdLoadState = MaxSdkBase.MaxAdLoadState.FailedToLoad,
                    LatencyMillis = 23,
                    Error = channelError
                });
                var info = new MaxSdkBase.AdInfo
                {
                    AdUnitIdentifier = unit, Placement = "entry", CreativeIdentifier = "creative",
                    Revenue = 0.012, NetworkName = "Test", RevenuePrecision = "exact", WaterfallInfo = waterfall
                };
                var foreign = new MaxSdkBase.AdInfo { AdUnitIdentifier = "external", Placement = "entry", Revenue = 1 };
                var count = sink.Events.Count;
                callbacks.OnAdLoadedEvent("external", foreign);
                callbacks.OnAdLoadedEvent(unit, foreign);
                callbacks.OnAdLoadFailedEvent("external", new MaxSdkBase.ErrorInfo { WaterfallInfo = waterfall });
                callbacks.OnAdRevenuePaidEvent("external", foreign);
                callbacks.OnAdRevenuePaidEvent(unit, foreign);
                TestAssert.That(sink.Events.Count == count && !flow.IsReady(format), "外部单元改变库存或留下了未归属收入.");

                // 加载完成后走真实适配器提交. 错误版位和错误单元不能关闭当前会话或提前发奖.
                callbacks.OnAdLoadedEvent(unit, info);
                var response = sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded).Data.Responses.Single();
                TestAssert.That(response is { Network: "Other", State: AdResponseState.Failed, LatencyMs: 23, ErrorCode: -5603 },
                    "实际加载成功时未保留允许采集的渠道响应.");
                var closed = 0;
                AdShowResult? result = null;
                var shown = interstitial
                    ? flow.TryShowInterstitial("entry", () => closed++)
                    : flow.TryShowRewarded("entry", value =>
                    {
                        result = value;
                        closed++;
                    });
                TestAssert.That(shown && MaxSdk.ShownUnit == unit + "/entry", "展示没有沿用真实单元和版位.");
                var wrongPlacement = new MaxSdkBase.AdInfo { AdUnitIdentifier = unit, Placement = "other" };
                callbacks.OnAdDisplayedEvent(unit, wrongPlacement);
                callbacks.OnAdHiddenEvent("external", foreign);
                callbacks.OnAdDisplayFailedEvent(unit, new MaxSdkBase.ErrorInfo(), wrongPlacement);
                callbacks.OnAdReceivedRewardEvent?.Invoke(unit, default, foreign);
                TestAssert.That(closed == 0 && result == null && sink.Events.Last().EventType == AdEventType.ShowSubmitted,
                    "非当前展示的事件改变了会话.");

                // 正确确认后只接受匹配点击. 关闭后重放旧点击, 并在新一轮加载时交付原会话的迟到收益.
                callbacks.OnAdDisplayedEvent(unit, info);
                callbacks.OnAdClickedEvent(unit, wrongPlacement);
                callbacks.OnAdClickedEvent(unit, foreign);
                callbacks.OnAdClickedEvent(unit, info);
                callbacks.OnAdReceivedRewardEvent?.Invoke(unit, default, info);
                TestAssert.That(closed == 0, "隐藏前提前交付了业务结果.");
                callbacks.OnAdHiddenEvent(unit, info);
                callbacks.OnAdClickedEvent(unit, info);
                callbacks.OnAdRevenuePaidEvent(unit, info);
                callbacks.OnAdRevenuePaidEvent(unit, info);
                var click = sink.Events.Single(item => item.EventType == AdEventType.ShowClicked);
                var revenue = sink.Events.Single(item => item.EventType == AdEventType.RevenuePaid);
                TestAssert.That(closed == 1 && result == (interstitial ? null : AdShowResult.Rewarded) && click.Data.ClickIndex == 1 &&
                    click.Data.LoadId == revenue.Data.LoadId && click.Data.ShowId == revenue.Data.ShowId &&
                    revenue.Data.RevenueUsd is { } usd && Math.Abs(usd - 0.012) < 1e-9, "点击、关闭、发奖或迟到收入归属错误.");

                // 退出后所有订阅都应撤销. 已排队的外部回调也不能继续在旧流程记账.
                var delayed = callbacks.OnAdRevenuePaidEvent;
                platform.Dispose();
                count = sink.Events.Count;
                delayed(unit, info);
                TestAssert.That(callbacks.IsEmpty && other.IsEmpty && MaxSdkCallbacks.OnSdkInitializedEvent == null &&
                    sink.Events.Count == count, "退出后仍保留 MAX 订阅或消费了迟到事件.");
            }
        }

        /// <summary>模拟 MAX 先隐藏后发奖, 同时核对无奖关闭、原展示时长和全屏互斥.</summary>
        internal static void RewardAfterHidden()
        {
            foreach (var grant in new[] { true, false })
            {
                // 手动推进帧边界. 先交付实收, 验证原有的收益关联被消费后仍能核对奖励的素材和渠道.
                var frame = new TaskCompletionSource<bool>();
                var waits = 0;
                using var platform = new MaxFullScreenPlatform(() =>
                {
                    waits++;
                    return frame.Task;
                });
                using var clock = new ManualScheduler();
                var sink = new RecordingAdEventSink();
                using var flow = new AdFlow(new AdFlowConfig(rewardedIds: ["rv"]), platform, platform,
                    platform.IsReady, scheduler: clock, tracker: new AdTracker(sink));
                platform.Bind(flow);
                flow.PreloadOnSdkReady();
                var callbacks = MaxSdkCallbacks.Rewarded;
                var info = new MaxSdkBase.AdInfo
                {
                    AdUnitIdentifier = "rv", Placement = "Revive", CreativeIdentifier = "current", NetworkName = "Test"
                };
                var results = new List<AdShowResult>();
                callbacks.OnAdLoadedEvent("rv", info);
                TestAssert.That(flow.TryShowRewarded("Revive", results.Add), "激励展示未提交.");
                callbacks.OnAdDisplayedEvent("rv", info);
                callbacks.OnAdRevenuePaidEvent("rv", info);
                clock.AdvanceBy(TimeSpan.FromSeconds(3));

                // 首次隐藏立即记录真实时长. 重复关闭、失败、点击和第二次请求都不能提前结束原会话.
                callbacks.OnAdHiddenEvent("rv", info);
                callbacks.OnAdHiddenEvent("rv", info);
                callbacks.OnAdDisplayFailedEvent("rv", new MaxSdkBase.ErrorInfo(), info);
                callbacks.OnAdClickedEvent("rv", info);
                var blocked = new List<AdShowResult>();
                TestAssert.That(!flow.TryShowRewarded("Busy", blocked.Add) && blocked.Single() == AdShowResult.Failed &&
                    sink.Events.Last().Data.RejectReason == AdRejectReason.FullScreenBusy && waits == 1 && results.Count == 0,
                    "等待补奖时重复排队、过早回调或释放了全屏权.");
                var closed = sink.Events.Single(item => item.EventType == AdEventType.ShowClosed);
                TestAssert.That(closed.Data.ShowDurationMs == 3000 && sink.Events.All(item => item.EventType != AdEventType.ShowClicked),
                    "展示时长或点击越过了隐藏时刻.");

                // 在下一帧结算前混入其他版位、单元、素材和渠道的旧奖励. 只有本次匹配的奖励允许锁定一次.
                callbacks.OnAdReceivedRewardEvent("rv", default, new MaxSdkBase.AdInfo { Placement = "Other" });
                callbacks.OnAdReceivedRewardEvent("other", default, info);
                callbacks.OnAdReceivedRewardEvent("rv", default, new MaxSdkBase.AdInfo { CreativeIdentifier = "old" });
                callbacks.OnAdReceivedRewardEvent("rv", default, new MaxSdkBase.AdInfo { NetworkName = "Other" });
                if (grant)
                {
                    callbacks.OnAdReceivedRewardEvent("rv", default, info);
                    callbacks.OnAdReceivedRewardEvent("rv", default, info);
                }
                TestAssert.That(results.Count == 0, "补奖期间提前交付结果.");

                // 推进一帧后再投递过期奖励. 每场展示只产生一个结果、一次关闭和一次补货.
                clock.AdvanceBy(TimeSpan.FromMilliseconds(17));
                frame.SetResult(true);
                callbacks.OnAdReceivedRewardEvent("rv", default, info);
                callbacks.OnAdHiddenEvent("rv", info);
                var rewards = sink.Events.Where(item => item.EventType == AdEventType.RewardReceived).ToArray();
                TestAssert.That(results.Single() == (grant ? AdShowResult.Rewarded : AdShowResult.Dismissed) &&
                    rewards.Length == (grant ? 1 : 0) && rewards.All(item => item.Data.ShowId == closed.Data.ShowId) &&
                    sink.Events.Count(item => item.EventType == AdEventType.ShowClosed) == 1 &&
                    sink.Events.Count(item => item.EventType == AdEventType.LoadRequested) == 2,
                    $"隐藏后的奖励、关闭或补货归属错误, grant={grant}.");
            }
        }

        /// <summary>等待任务异常时恢复游戏, 退出后到达的旧任务不能结算到新一轮.</summary>
        internal static void RewardWaitLifecycle()
        {
            // 绑定真实适配器. 第一场等待失败, 第二场等待期间退出, 两场使用同一单元和版位.
            var failedFrame = new TaskCompletionSource<bool>();
            var exitFrame = new TaskCompletionSource<bool>();
            var frames = new Queue<Task>([failedFrame.Task, exitFrame.Task]);
            var platform = new MaxFullScreenPlatform(frames.Dequeue);
            using var flow = new AdFlow(new AdFlowConfig(rewardedIds: ["rv"]), platform, platform, platform.IsReady);
            platform.Bind(flow);
            flow.PreloadOnSdkReady();
            var callbacks = MaxSdkCallbacks.Rewarded;
            var info = new MaxSdkBase.AdInfo { AdUnitIdentifier = "rv", Placement = "Booster" };
            var results = new List<AdShowResult>();
            callbacks.OnAdLoadedEvent("rv", info);
            TestAssert.That(flow.TryShowRewarded("Booster", results.Add), "首场激励未提交.");
            callbacks.OnAdDisplayedEvent("rv", info);
            callbacks.OnAdHiddenEvent("rv", info);
            failedFrame.SetException(new InvalidOperationException("模拟单帧调度异常."));
            TestAssert.That(results.Single() == AdShowResult.Dismissed, "等待异常未按已确认的关闭结果收尾.");

            // 恢复后可以重用原单元. 退出时解除静态订阅, 已捕获的委托和旧任务都不得再通知游戏.
            callbacks.OnAdLoadedEvent("rv", info);
            TestAssert.That(flow.TryShowRewarded("Booster", results.Add), "等待异常未释放展示权.");
            callbacks.OnAdDisplayedEvent("rv", info);
            callbacks.OnAdHiddenEvent("rv", info);
            var delayed = callbacks.OnAdReceivedRewardEvent;
            platform.Dispose();
            delayed("rv", default, info);
            exitFrame.SetResult(true);
            TestAssert.That(results.Count == 1 && callbacks.IsEmpty, "退出后仍收到旧会话的奖励或关闭.");
        }
    }
}
