using System;
using System.Linq;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class AdLoadIsolationTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 两次请求使用相同格式.
        private const string Unit = "base"; // 重试复用相同单元.

        /// <summary>旧回调不能结算新请求, 接收器异常不能中断重试.</summary>
        internal static void LateCallbacks()
        {
            // 分别验证关闭采集和第一个接收器抛错的情况.
            var sink = new RecordingAdEventSink();
            var broken = new RecordingAdEventSink { OnTrack = _ => throw new InvalidOperationException("模拟接收失败.") };
            foreach (var tracker in new[] { new AdTracker(), new AdTracker(broken, sink) })
            {
                using var clock = new ManualScheduler();
                var loader = new RequestLoader();
                using var flow = new AdFlow(new AdFlowConfig(new[] { Unit }), loader,
                    new RecordingAdPresenter(), (_, _) => true, scheduler: clock, tracker: tracker);

                // 首次失败后等待真实重试发出, 检查错误分类和目标结果均能到达正常接收器.
                flow.PreloadOnSdkReady();
                var first = loader.LastId;
                flow.OnAdLoadFailed(Format, Unit, "模拟原始错误", errorCode: 204, loadId: first);
                if (tracker.Enabled)
                {
                    var failed = sink.Events.Single(item => item.EventType == AdEventType.LoadFailed).Data;
                    TestAssert.That(failed.ErrorCode == 204 && failed.ErrorMessage == "PlatformFailure" && failed.LoadId == first &&
                        sink.Events.Any(item => item.EventType == AdEventType.DecisionResolved), "错误详情泄露或接收器影响后续分发.");
                }
                clock.AdvanceBy(TimeSpan.FromSeconds(2));
                var retry = loader.LastId;
                TestAssert.That(first != null && retry != null && first != retry, "重试未分配独立标识.");

                // 旧成功、旧失败和无标识回调均不能占用或清除新的在途请求.
                flow.OnAdLoaded(Format, Unit, first);
                flow.OnAdLoadFailed(Format, Unit, canRetry: false, loadId: first);
                flow.OnAdLoaded(Format, Unit);
                flow.OnAdLoadFailed(Format, Unit, canRetry: false);
                TestAssert.That(!flow.TryShowRewarded("test", null), "旧回调误占新请求.");
                flow.OnAdLoaded(Format, Unit, retry);
                TestAssert.That(flow.TryShowRewarded("test", null), "新请求被旧失败回调清除.");
                if (tracker.Enabled)
                    TestAssert.That(sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded).Data.LoadId == retry,
                        "成功事件未关联真实重试.");
            }
        }

        private sealed class RequestLoader : IAdRequestLoader
        {
            internal string LastId { get; private set; } // 最近发单标识.

            /// <inheritdoc/>
            public void Load(AdFormat format, string adUnitId, string loadId) => LastId = loadId;

            /// <inheritdoc/>
            public void Load(AdFormat format, string adUnitId) => throw new InvalidOperationException("未提供标识.");
        }
    }
}
