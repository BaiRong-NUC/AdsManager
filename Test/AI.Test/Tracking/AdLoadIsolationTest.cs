using System;
using System.Linq;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>验证同单元的跨请求隔离, 以及决策快照与事件输出的独立性.</summary>
    internal static class AdLoadIsolationTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 单档复用同一格式和单元.
        private const string Unit = "base"; // 所有模拟回调的单元 ID 相同.

        /// <summary>新请求开始后, 上次请求的迟到成功或不可重试失败均不能结算新请求.</summary>
        internal static void LateCallbacks()
        {
            // 关闭采集后仍需校验平台回传的 ID, 两种模式执行同一组回调.
            var sink = new RecordingAdEventSink();
            foreach (var tracker in new[] { new AdTracker(), new AdTracker(sink) })
            {
                using var clock = new ManualScheduler();
                var loader = new RequestLoader();
                using var flow = new AdFlow(new AdFlowConfig(new[] { Unit }), loader,
                    new RecordingAdPresenter(), (_, _) => true, scheduler: clock, tracker: tracker);

                // 首发失败并等到重试已进入 Loading, 让旧回调与新请求的格式和单元完全相同.
                flow.PreloadOnSdkReady();
                var first = loader.LastId;
                flow.OnAdLoadFailed(Format, Unit, loadId: first);
                clock.AdvanceBy(TimeSpan.FromSeconds(2));
                var retry = loader.LastId;
                TestAssert.That(first != null && retry != null && first != retry, "重试未分配独立平台请求标识.");

                // 旧成功不能使库存可展示, 旧失败和漏传 ID 不能禁用或释放重试.
                flow.OnAdLoaded(Format, Unit, first);
                flow.OnAdLoadFailed(Format, Unit, canRetry: false, loadId: first);
                flow.OnAdLoaded(Format, Unit);
                flow.OnAdLoadFailed(Format, Unit, canRetry: false);
                TestAssert.That(!flow.TryShowRewarded("test", null), "旧成功或无标识回调误占新请求.");

                // 只有重试本身的成功可以交付, 事件必须使用平台实际收到的标识.
                flow.OnAdLoaded(Format, Unit, retry);
                TestAssert.That(flow.TryShowRewarded("test", null), "新请求被旧失败回调清除.");
                if (tracker.Enabled)
                {
                    var success = sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded);
                    var failure = sink.Events.Single(item => item.EventType == AdEventType.LoadFailed);
                    TestAssert.That(success.Data.LoadId == retry && failure.Data.LoadId == first,
                        "事件 ID 与真实平台请求不一致.");
                }
            }
        }

        /// <summary>任一输出失败不阻断另一条路径, 外部存储持有的快照也不随决策更新.</summary>
        internal static void SeparateHistories()
        {
            // 先使事件接收器抛错, 再使决策存储抛错. 两轮使用相同的真实失败说明.
            foreach (var failSave in new[] { false, true })
            {
                var runtime = new SnapshotRuntime { FailSave = failSave };
                var sink = new RecordingAdEventSink();
                if (!failSave)
                    sink.OnTrack = _ => throw new InvalidOperationException("模拟事件接收失败.");
                using var flow = new AdFlow(new AdFlowConfig(new[] { Unit }), new RequestLoader(),
                    new RecordingAdPresenter(), (_, _) => true, runtime: runtime, tracker: new AdTracker(sink));
                flow.PreloadOnSdkReady();

                // 根据请求事件回传原始标识, 决策保留诊断详情, 事件只保留错误分类和数值码.
                var request = sink.Events.Single(item => item.EventType == AdEventType.LoadRequested);
                flow.OnAdLoadFailed(Format, Unit, "模拟原始错误", errorCode: 204, loadId: request.Data.LoadId);
                TestAssert.That(runtime.Original.LastFailedTier == 0, "核心修改了运行环境提供的原始快照.");
                if (failSave)
                {
                    var failed = sink.Events.Single(item => item.EventType == AdEventType.LoadFailed);
                    TestAssert.That(failed.Data.ErrorCode == 204 && failed.Data.ErrorMessage == "PlatformFailure"
                        && sink.Events.Last().EventType == AdEventType.DecisionResolved, "保存失败阻断采集或泄露原始信息.");
                }
                else
                    TestAssert.That(runtime.Saved?.FailureReason == "模拟原始错误" && runtime.Saved.LastFailedTier == 1,
                        "采集异常影响决策历史.");
            }
        }

        private sealed class RequestLoader : IAdRequestLoader
        {
            internal string LastId { get; private set; } // 最近一次发给平台的请求标识.

            /// <inheritdoc/>
            public void Load(AdFormat format, string adUnitId, string loadId)
            {
                LastId = loadId;
            }

            /// <inheritdoc/>
            public void Load(AdFormat format, string adUnitId)
            {
                throw new InvalidOperationException("支持关联的平台不应使用旧入口.");
            }
        }

        private sealed class SnapshotRuntime : IAdDecisionRuntime
        {
            public string Device => "test"; // 固定设备输入.
            internal bool FailSave { private get; init; } // 模拟外部存储写入失败.
            internal AdDecisionHistory Original { get; } = new(); // 初始化时借给核心读取的快照.
            internal AdDecisionHistory Saved { get; private set; } // 最后成功保存的业务快照.

            /// <inheritdoc/>
            public AdDecisionHistory Read(AdFormat format) => Original;

            /// <inheritdoc/>
            public void Save(AdFormat format, AdDecisionHistory history)
            {
                if (FailSave)
                    throw new InvalidOperationException("模拟决策存储失败.");
                Saved = history;
            }
        }
    }
}
