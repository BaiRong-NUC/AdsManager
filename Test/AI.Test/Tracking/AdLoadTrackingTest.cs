using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>通过真实核心入口和模拟平台核对决策、加载、重试与库存来源.</summary>
    internal static class AdLoadTrackingTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 默认测试的广告格式.
        private static readonly AdFlowConfig Single = new(new[] { "base" }); // 同一档兼任基准和目标.
        private static readonly AdFlowConfig Dual = new(["base", "target"]) { LowerOnLoadFailure = false }; // 同档退避与父请求关联.

        /// <summary>双档并行加载, 目标先失败再成功时只更新同一轮决策.</summary>
        internal static void DualLoadAndRetry()
        {
            // 每轮只有一次正式决策, 重复预加载不生成额外请求.
            using var clock = new ManualScheduler();
            var sink = new RecordingAdEventSink();
            var events = sink.Events;
            using var flow = new AdFlow(Dual, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                TestPrices.First, scheduler: clock, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            TestAssert.That(!flow.TryPreloadRewarded() && events.Count == 3, "重复预加载产生了额外事件.");
            var decision = events[0].Data.DecisionId;
            var target = events[2].Data;
            TestAssert.That(decision != null && events.All(item => item.Data.DecisionId == decision), "双档没有共用决策.");
            TestAssert.That(events[1].Data.ActualTier == AdTier.Base && events[1].Data.AdUnitId == "base"
                && target.AdUnitId == "target" && target.TargetTier == (AdTier)2 && target.ActualTier == (AdTier)2
                && target.LoadId != null && target.LoadId != events[1].Data.LoadId && target.LoadReason == AdLoadReason.Startup,
                "基准和目标请求标识或档位错误.");

            // 重复失败不能再次安排退避, 基准成功不能替代目标结果.
            clock.AdvanceBy(TimeSpan.FromMilliseconds(125));
            flow.OnAdLoadFailed(Format, "target", "模拟详情", errorCode: 204);
            flow.OnAdLoadFailed(Format, "target");
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(events[3].Data.LoadDurationMs == 125 && events[3].Data.ErrorCode == 204
                && events[3].Data.ErrorMessage != "模拟详情", "失败耗时、错误码或受控说明错误.");
            TestAssert.That(events[4].Data.RetryDelayMs == 2000 && events[4].Data.LoadId == target.LoadId
                && events[5].Data.TargetAvailable == false, "失败的决策反馈或退避归属错误.");

            // 到期生成新 ID 并关联失败请求, 同轮成功反馈必须引用重试请求.
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            clock.AdvanceBy(TimeSpan.FromMilliseconds(75));
            flow.OnAdLoaded(Format, "target");
            flow.OnAdLoaded(Format, "target");
            var retry = events[7].Data;
            TestAssert.That(retry.ParentLoadId == target.LoadId && retry.LoadId != target.LoadId
                && retry.RetryCount == 1 && retry.LoadReason == AdLoadReason.Retry, "重试来源不完整.");
            TestAssert.That(events[8].Data.LoadDurationMs == 75 && events[9].Data.LoadId == retry.LoadId
                && events[9].Data.TargetAvailable == true && events[9].Data.DecisionId == decision, "重试成功未更新原决策.");
            TestAssert.That(events.Select(item => item.EventType).SequenceEqual(new[]
            {
                AdEventType.DecisionSelected, AdEventType.LoadRequested, AdEventType.LoadRequested,
                AdEventType.LoadFailed, AdEventType.LoadRetryScheduled, AdEventType.DecisionResolved,
                AdEventType.LoadSucceeded, AdEventType.LoadRequested, AdEventType.LoadSucceeded, AdEventType.DecisionResolved
            }), "双档事件顺序错误或重复记录结果.");
        }

        /// <summary>基准重试跨过指数上限, 退出只取消尚未到期的任务一次.</summary>
        internal static void RetryLimitAndExit()
        {
            // 首次主动预加载只产生一条请求. 每次失败后都等到实际截止时间.
            using var clock = new ManualScheduler();
            var sink = new RecordingAdEventSink();
            using var flow = new AdFlow(Single, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                scheduler: clock, tracker: new AdTracker(sink));
            flow.TryPreloadRewarded();
            var previous = sink.Events.Single(item => item.EventType == AdEventType.LoadRequested).Data;
            TestAssert.That(previous.LoadReason == AdLoadReason.Preload && previous.RetryCount == 0, "首次预加载原因错误.");
            for (var attempt = 1; attempt <= 8; attempt++)
            {
                flow.OnAdLoadFailed(Format, "base");
                clock.AdvanceBy(TimeSpan.FromSeconds(1 << Math.Min(attempt, 6)));
                var current = sink.Events.Last().Data;
                TestAssert.That(current.ParentLoadId == previous.LoadId && current.RetryCount == attempt,
                    "真实重试序号被退避上限截断或父请求不正确.");
                previous = current;
            }

            // 最后一次等待未到期即退出, 重复释放及迟到回调都不能产生新业务事件.
            flow.OnAdLoadFailed(Format, "base");
            var count = sink.Events.Count;
            ExitWithLateCallback(flow);
            clock.AdvanceBy(TimeSpan.FromMinutes(2));
            var cancellation = sink.Events.Single(item => item.EventType == AdEventType.LoadRetryCancelled);
            TestAssert.That(cancellation.Data.LoadId == previous.LoadId && sink.Events.Count == count + 1, "取消事件重复或归属错误.");
        }

        /// <summary>模拟宿主退出后重复清理和平台迟到回调.</summary>
        /// <param name="flow">等待取消退避的广告流程.</param>
        private static void ExitWithLateCallback(AdFlow flow)
        {
            flow.Dispose();
            flow.Dispose();
            flow.OnAdLoaded(Format, "base");
        }

        /// <summary>换轮保留已就绪的基准库存, 到期后仍按原始加载计算缓存时长.</summary>
        internal static void CrossRoundExpiration()
        {
            // 先加载两档, 目标展示关闭后继续使用第一轮的基准库存.
            using var clock = new ManualScheduler();
            var sink = new RecordingAdEventSink();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, new RecordingAdLoader(), presenter, (_, id) => id == "target",
                TestPrices.First, scheduler: clock, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            var original = sink.Events[1].Data;
            clock.AdvanceBy(TimeSpan.FromSeconds(5));
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoaded(Format, "target");
            TestAssert.That(flow.TryShowRewarded("first", null), "目标无法展示.");
            presenter.Requests.Single().OnAdClosed();
            var next = sink.Events.Last().Data;
            TestAssert.That(next.LoadReason == AdLoadReason.Closed && next.DecisionId != original.DecisionId,
                "正常关闭未推进决策或未保留补货原因.");

            // 仅旧基准就绪, 满一分钟时明确失效, 事件同时保留两轮决策.
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            var expired = sink.Events.Single(item => item.EventType == AdEventType.InventoryExpired).Data;
            TestAssert.That(expired.LoadId == original.LoadId && expired.LoadDecisionId == original.DecisionId
                && expired.DecisionId == next.DecisionId && expired.CacheDurationMs == 60000, "跨轮库存来源或缓存时长错误.");
            var refill = sink.Events.Last().Data;
            TestAssert.That(refill.LoadReason == AdLoadReason.Expired && refill.LoadId != original.LoadId
                && refill.ParentLoadId == null && refill.RetryCount == 0, "过期补货误用了重试关系.");
        }

        /// <summary>目标退避期间展示基准后降档, 核对实际取消和展示失败补货.</summary>
        internal static void ChangeTargetAndRecover()
        {
            // 基准先就绪, 目标失败并登记退避后立即使用基准.
            using var clock = new ManualScheduler();
            var sink = new RecordingAdEventSink();
            var presenter = new RecordingAdPresenter();
            var calls = 0;
            using var flow = new AdFlow(Dual, new RecordingAdLoader(), presenter, (_, _) => true,
                _ => Task.FromResult<double?>(++calls == 1 ? 1 : null), scheduler: clock, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            var failedId = sink.Events.Last().Data.LoadId;
            TestAssert.That(flow.TryShowRewarded("fallback", null), "兜底展示失败.");
            presenter.Requests.Single().OnAdClosed();
            var cancelled = sink.Events.Single(item => item.EventType == AdEventType.LoadRetryCancelled);
            TestAssert.That(cancelled.Data.LoadId == failedId, "换档取消未引用原目标.");

            // 新基准展示失败后恢复原档, 随后模拟不可重试错误, 不应记录额外退避.
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(flow.TryShowRewarded("second", null), "未获得新基准库存.");
            presenter.Requests.Last().OnAdDisplayFailed();
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(sink.Events.Last().Data.LoadReason == AdLoadReason.DisplayFailed, "展示失败被误记为过期.");
            flow.OnAdLoadFailed(Format, "base", canRetry: false, errorCode: -5603);
            TestAssert.That(sink.Events.Count(item => item.EventType == AdEventType.LoadRetryScheduled) == 1,
                "不可重试错误登记了退避.");
        }

        /// <summary>同步成功后平台抛错不应重复结算, 直接抛错只产生一条失败记录.</summary>
        internal static void SynchronousCallbacks()
        {
            // 两种格式复用同一单元名, 先让激励同步成功再抛错, 插屏直接抛错.
            var loader = new RecordingAdLoader();
            var sink = new RecordingAdEventSink();
            var config = new AdFlowConfig(new[] { "same" }, new[] { "same" });
            using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true, tracker: new AdTracker(sink));
            BindSynchronousFailure(loader, flow);
            flow.PreloadOnSdkReady();

            // 每种格式都应独立完成一次请求和一次决策反馈, 异常不得覆盖先到的成功.
            var success = sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded);
            var failure = sink.Events.Single(item => item.EventType == AdEventType.LoadFailed);
            TestAssert.That(success.Format == Format && failure.Format == AdFormat.INTER && success.Data.LoadId != failure.Data.LoadId,
                "同步结果误归其他格式或被异常覆盖.");
            foreach (var result in new[] { success, failure })
            {
                var request = sink.Events.Single(item => item.Format == result.Format && item.EventType == AdEventType.LoadRequested);
                TestAssert.That(request.Sequence < result.Sequence && request.Data.LoadId == result.Data.LoadId,
                    "同步回调先于请求事件或关联丢失.");
            }
        }

        /// <summary>绑定同步成功后抛错和直接抛错两条路径.</summary>
        /// <param name="loader">模拟加载平台.</param>
        /// <param name="flow">同步接收平台结果的流程.</param>
        private static void BindSynchronousFailure(RecordingAdLoader loader, AdFlow flow)
        {
            loader.OnRequest = (format, id) =>
            {
                // 仅激励已有成功终态, 插屏仍需由异常结束请求.
                if (format == Format)
                    flow.OnAdLoaded(format, id);
                throw new InvalidOperationException("模拟平台抛错.");
            };
        }

        /// <summary>启动时推理未返回, 基准先加载成功, 正式采用目标时复用旧来源.</summary>
        internal static void DelayedDecision()
        {
            // 在没有决策时先准备基准, 不能强行把后续发布的 ID 写入原始请求.
            var pending = new TaskCompletionSource<double?>();
            var sink = new RecordingAdEventSink();
            var config = new AdFlowConfig(new[] { "base", "target" })
            {
                Diagnostics = new AdTrackingOptions { FloorUsd = (_, _) => 0, ConfigVersion = "v1" },
                ModelContext = () => new AdModelContext { Country = "Japan" }
            };
            using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                _ => pending.Task, tracker: new AdTracker(sink));
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            var request = sink.Events.First().Data;
            TestAssert.That(request.DecisionId == null && request.LoadOrigin.Country == "JP" && request.LoadOrigin.ConfigVersion == "v1"
                && sink.Events.Count == 2, "异步预测期间丢失来源或提前采用决策.");

            // 正式采用基准只确认结果, 不再次发单或记录加载成功.
            config.Diagnostics.FloorUsd = (_, _) => null;
            config.Diagnostics.ConfigVersion = "v2";
            pending.SetResult(null);
            var choice = sink.Events.Single(item => item.EventType == AdEventType.DecisionSelected).Data;
            var input = choice.PredictionInput ?? throw new InvalidOperationException("缺少预测前快照.");
            var adopted = choice.Adopted ?? throw new InvalidOperationException("缺少采用快照.");
            var ready = adopted.Candidates[0];
            TestAssert.That(ready.Tier == 1 && ready.LoadId == request.LoadId && ready.CacheAgeMs >= 0 && !ready.IsRetrying
                && ready.LowerBound == null && input.Candidates[1].LowerBound == 0, "异步加载来源或区间下界错误.");
            TestAssert.That(input.ThroughSequence == 0 && input.Candidates[0].State == "Idle" && input.Candidates[0].CanRequest
                && input.Candidates[0].FloorUsd == 0 && input.ConfigVersion == "v1"
                && adopted.ThroughSequence == 2 && ready.State == "Ready" && !ready.CanRequest && !ready.IsDisabled
                && adopted.Candidates[0].FloorUsd == null, "采用时状态污染了原始预测输入.");

            // 一个接收器修改自己读取的候选列表, 不能改变其他接收器或文件看到的样本.
            input.Candidates[0].AdUnitId = "changed";
            TestAssert.That(choice.PredictionInput.Candidates[0].AdUnitId == "base", "候选快照未隔离.");
            var resolved = sink.Events.Single(item => item.EventType == AdEventType.DecisionResolved).Data;
            TestAssert.That(sink.Events.Count == 4 && resolved.LoadId == request.LoadId && resolved.LoadDecisionId == null
                && resolved.LoadOrigin == request.LoadOrigin && resolved.DecisionOrigin.ConfigVersion == "v1"
                && resolved.DecisionId != null && resolved.TargetAvailable == true, "异步决策复用库存时来源错误.");
        }

        /// <summary>接收器抛错及采集关闭均不影响实际加载和展示.</summary>
        internal static void OptionalTracking()
        {
            // 首个接收器只在真实请求时抛错, 后续接收器仍需看到完整结果.
            var broken = new RecordingAdEventSink();
            broken.OnTrack = item =>
            {
                if (item.EventType == AdEventType.LoadRequested)
                    throw new InvalidOperationException("模拟记录失败.");
            };
            var sink = new RecordingAdEventSink();
            foreach (var tracker in new[] { new AdTracker(), new AdTracker(broken, sink) })
            {
                // 在相同单档配置下分别关闭和启用采集, 两次业务结果一致.
                var loader = new RecordingAdLoader();
                using var flow = new AdFlow(Single, loader, new RecordingAdPresenter(), (_, _) => true, tracker: tracker);
                flow.PreloadOnSdkReady();
                flow.OnAdLoaded(Format, "base");
                TestAssert.That(loader.Requests.Count == 1 && flow.TryShowRewarded("test", null), "采集影响业务行为.");
            }
            TestAssert.That(sink.Events.Select(item => item.EventType).SequenceEqual(new[]
                {
                    AdEventType.DecisionSelected, AdEventType.LoadRequested, AdEventType.LoadSucceeded,
                    AdEventType.DecisionResolved, AdEventType.ShowRequested, AdEventType.ShowSubmitted
                }),
                "接收器抛错阻断了后续采集.");
        }

    }
}
