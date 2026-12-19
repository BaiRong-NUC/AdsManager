using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Test.Simulated;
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
                // 从已初始化的 MAX 启动. 每次只配置一种格式, 另一种应当没有任何订阅.
                var interstitial = format == AdFormat.INTER;
                var unit = interstitial ? "sdk-inter" : "sdk-reward";
                var config = interstitial ? new AdFlowConfig(interstitialIds: [unit]) : new AdFlowConfig(rewardedIds: [unit]);
                var callbacks = interstitial ? MaxSdkCallbacks.Interstitial : MaxSdkCallbacks.Rewarded;
                var other = interstitial ? MaxSdkCallbacks.Rewarded : MaxSdkCallbacks.Interstitial;
                var sink = new RecordingAdEventSink();
                var platform = new MaxFullScreenPlatform(() => Task.CompletedTask);
                using var flow = new AdFlow(config, platform, platform, platform.IsReady, tracker: new AdTracker(sink));
                platform.Initialize(flow, flow.PreloadOnSdkReady);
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
    }
}
