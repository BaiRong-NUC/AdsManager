using System;
using System.Linq;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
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
                var loader = new RecordingAdLoader { ReturnsLoadId = true };
                using var flow = new AdFlow(new AdFlowConfig(new[] { Unit }), loader,
                    new RecordingAdPresenter(), (_, _) => true, scheduler: clock, tracker: tracker);

                // 首次失败后等待真实重试发出, 检查错误分类和目标结果均能到达正常接收器.
                flow.PreloadOnSdkReady();
                var first = loader.LastLoadId;
                flow.OnAdLoadFailed(Format, Unit, "模拟原始错误", errorCode: 204, loadId: first);
                if (tracker.Enabled)
                {
                    var failed = sink.Events.Single(item => item.EventType == AdEventType.LoadFailed).Data;
                    TestAssert.That(failed.ErrorCode == 204 && failed.ErrorMessage == "PlatformFailure" && failed.LoadId == first &&
                        sink.Events.Any(item => item.EventType == AdEventType.DecisionResolved), "错误详情泄露或接收器影响后续分发.");
                }
                clock.AdvanceBy(TimeSpan.FromSeconds(2));
                var retry = loader.LastLoadId;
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

        /// <summary>MAX 无法回传加载键时仍按格式和单元隔离库存, 显式错误的标识必须拒绝.</summary>
        internal static void MaxCallbacks()
        {
            // 两种格式同时请求同名单元. 每次发单交给加载器的标识都应与请求事件一致.
            var loader = new RecordingAdLoader();
            var sink = new RecordingAdEventSink();
            var config = new AdFlowConfig([Unit], [Unit]);
            using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            var loads = sink.Events.Where(item => item.EventType == AdEventType.LoadRequested).ToArray();
            var rewarded = loads.Single(item => item.Format == Format).Data.LoadId;
            var interstitial = loads.Single(item => item.Format == AdFormat.INTER).Data.LoadId;
            TestAssert.That(rewarded != interstitial && loader.LastLoadId == loads.Last().Data.LoadId, "发单键缺失或跨格式重复.");

            // 先交换两次请求的标识, 再通过 MAX 实际能提供的字段投递终态. 错误回调不得提前释放在途状态.
            flow.OnAdLoaded(Format, Unit, interstitial);
            flow.OnAdLoadFailed(AdFormat.INTER, Unit, loadId: rewarded);
            TestAssert.That(sink.Events.All(item => item.EventType is not (AdEventType.LoadSucceeded or AdEventType.LoadFailed)),
                "错误标识提前结算了其他格式的库存.");
            flow.OnAdLoaded(AdFormat.INTER, Unit);
            flow.OnAdLoadFailed(Format, Unit, canRetry: false, errorCode: -5603);

            // 只允许插屏展示. 激励的无效单元应停止发单, 两份终态沿用各自的原始加载键.
            TestAssert.That(sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded).Data.LoadId == interstitial &&
                sink.Events.Single(item => item.EventType == AdEventType.LoadFailed).Data.LoadId == rewarded &&
                !flow.TryPreloadRewarded() && !flow.TryShowRewarded("revive", null) && flow.TryShowInterstitial("win"),
                "MAX 无标识回调错误归属、重复请求或展示了错误库存.");
        }
    }
}
