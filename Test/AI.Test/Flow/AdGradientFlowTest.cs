using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>用两种格式的模拟平台验证串行发单、跨轮等待和展示估值选择.</summary>
    internal static class AdGradientFlowTest
    {
        /// <summary>预测到最高档时, 同步回调、事件重入和手动预加载都不能多发梯度.</summary>
        internal static void SerialRequests()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            foreach (var synchronous in new[] { true, false })
            {
                // 使用三个梯度让连续退档错误可见. 两个格式均使用默认退档配置.
                using var clock = new ManualScheduler();
                var loader = new RecordingAdLoader();
                var presenter = new RecordingAdPresenter();
                var sink = new RecordingAdEventSink();
                string[] ids = ["base", "P75", "P85", "P95"];
                var config = format == AdFormat.INTER
                    ? new AdFlowConfig(interstitialIds: ids, interstitialBoundaries: [20, 30])
                    : new AdFlowConfig(rewardedIds: ids, rewardedBoundaries: [20, 30]);
                using var flow = new AdFlow(config, loader, presenter, (_, _) => true,
                    _ => Task.FromResult<double?>(130), clock, new AdTracker(sink));

                // 先绑定会同步进入备货流程的回调, 再启动首次请求.
                BindCallbacks(flow, loader, sink, synchronous);
                flow.PreloadOnSdkReady();
                flow.OnAdLoaded(format, "base");

                // 异步组在两档各自等待期间推进时间并重复备货, 没有明确终态就不能加载下一档.
                if (!synchronous)
                {
                    foreach (var id in new[] { "P95", "P85" })
                    {
                        clock.AdvanceBy(TimeSpan.FromMinutes(2));
                        flow.OnForeground();
                        TestAssert.That(!flow.TryPreloadInterstitial() && !flow.TryPreloadRewarded() &&
                            loader.Requests.Last() == (format, id), "等待终态时提前加载了其他档位.");
                        flow.OnAdLoadFailed(format, id, "no fill");
                        flow.OnAdLoadFailed(format, id, "duplicate");
                    }
                }

                // 两笔失败后只允许展示真实基准, 不允许继续请求 P75 或同档重试.
                clock.AdvanceBy(TimeSpan.FromMinutes(2));
                var shown = format == AdFormat.INTER ? flow.TryShowInterstitial("win") : flow.TryShowRewarded("revive", null);
                var submitted = sink.Events.Single(item => item.EventType == AdEventType.ShowSubmitted).Data;
                TestAssert.That(shown && submitted.TargetTier == (AdTier)4 && submitted.ActualTier == AdTier.Base &&
                    submitted.FallbackReason == "LoadFailed" && loader.Requests.Select(item => item.AdUnitId).SequenceEqual(["base", "P95", "P85"]),
                    $"梯度重复、越级或未使用基准, format={format}, synchronous={synchronous}.");
            }
        }

        /// <summary>在加载终态分发中模拟游戏重入, 可选在平台调用返回前投递失败.</summary>
        /// <param name="flow">本场景接收回调的流程.</param>
        /// <param name="loader">当前场景的模拟平台.</param>
        /// <param name="sink">仅在本场景同步分发的本地接收器.</param>
        /// <param name="synchronous">是否由加载调用直接返回失败.</param>
        private static void BindCallbacks(AdFlow flow, RecordingAdLoader loader, RecordingAdEventSink sink, bool synchronous)
        {
            // 失败事件在单元恢复 Idle 后分发, 此时重入备货最容易抢在退档逻辑前重发原档.
            sink.OnTrack = item =>
            {
                if (item.EventType is AdEventType.LoadFailed or AdEventType.DecisionResolved)
                {
                    flow.TryPreloadRewarded();
                    flow.TryPreloadInterstitial();
                }
            };

            // 只让非基准请求同步失败, 保留基准供最后一次真实展示.
            if (synchronous)
                loader.OnRequest = (kind, id) =>
                {
                    if (id != "base")
                        flow.OnAdLoadFailed(kind, id);
                };
        }

        /// <summary>同轮过期补货或展示失败补货已用完两次请求时, 不能再退一档.</summary>
        internal static void RefillLimit()
        {
            foreach (var expired in new[] { true, false })
            foreach (var lower in new[] { true, false })
            {
                // 默认组关闭采集验证独立计次. 同档重试组记录事件, 检查额度耗尽时也没有无效等待.
                using var clock = new ManualScheduler();
                var loader = new RecordingAdLoader();
                var presenter = new RecordingAdPresenter();
                var sink = new RecordingAdEventSink();
                var config = new AdFlowConfig(interstitialIds: ["base", "low", "high"], interstitialBoundaries: [5])
                {
                    LowerOnLoadFailure = lower
                };
                using var flow = new AdFlow(config, loader, presenter, (_, id) => id == "base" || !expired,
                    _ => Task.FromResult<double?>(7), clock, lower ? null : new AdTracker(sink));

                // 首笔梯度成功后由不同的非加载失败原因释放.
                flow.PreloadOnSdkReady();
                flow.OnAdLoaded(AdFormat.INTER, "base");
                flow.OnAdLoaded(AdFormat.INTER, "high");
                if (expired)
                    flow.OnForeground();
                else
                {
                    TestAssert.That(flow.TryShowInterstitial("first"), "首次展示未提交.");
                    presenter.Requests.Single().OnAdDisplayFailed();
                }

                // 第二笔只能补同档. 该笔失败后手动和自动备货都不能追加第三次请求.
                clock.AdvanceBy(TimeSpan.Zero);
                flow.OnAdLoadFailed(AdFormat.INTER, "high");
                clock.AdvanceBy(TimeSpan.FromMinutes(1));
                TestAssert.That(!sink.Events.Any(item => item.EventType == AdEventType.LoadRetryScheduled) &&
                    !flow.TryPreloadInterstitial() && loader.Requests.Select(item => item.AdUnitId).SequenceEqual(["base", "high", "high"]) &&
                    flow.TryShowInterstitial("next") && presenter.Requests.Last().AdUnitId == "base", "补货绕过两笔上限或误触发降档.");
            }
        }

        /// <summary>同格式两份就绪库存按有效单次美元估值比较, 复核未通过时转用另一份.</summary>
        internal static void PreferValue()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            foreach (var mode in new[] { "base", "gradient", "equal", "missing", "invalid", "expired", "error" })
            {
                // 使用首轮普通库存, 基准在部分场景中估值更高. 平台复核次数用于检测重复查询.
                using var scene = new ProbeScenario(format);
                var checks = 0;
                scene.Ready = id =>
                {
                    checks++;
                    if (id == "base" && mode == "error")
                        throw new InvalidOperationException("模拟高估值基准复核异常.");
                    return id != "base" || mode != "expired";
                };
                var price = mode switch
                {
                    "gradient" => 0.009,
                    "equal" => 0.008,
                    "missing" => (double?)null,
                    "invalid" => -1,
                    _ => 0d
                };
                scene.Flow.OnAdLoaded(format, "base", null, new AdPlatformInfo { ValueUsd = 0.008 });
                scene.Flow.OnAdLoaded(format, "low", null, new AdPlatformInfo { ValueUsd = price });

                // 价格未知、异常或同价时优先梯度. 基准失效或复核异常才需要第二次查询.
                TestAssert.That(scene.Show(), "可用库存未展示.");
                var session = scene.Presenter.Requests.Single();
                var shown = scene.Events.Events.Single(item => item.EventType == AdEventType.ShowSubmitted &&
                    item.Data.DecisionId == scene.Decision.Data.DecisionId).Data;
                TestAssert.That(session.AdUnitId == (mode == "base" ? "base" : "low") &&
                    checks == (mode is "expired" or "error" ? 2 : 1) && shown.FallbackReason == (mode == "base" ? "HigherBaseValue" : null),
                    $"估值排序或复核次数异常, format={format}, mode={mode}.");
                if (mode != "base")
                    continue;

                // 较贵基准展示后, 上轮未消费的梯度应直接服务下一次机会并保留原加载键.
                session.OnDisplayed();
                session.OnAdClosed();
                var load = scene.Events.Events.Single(item => item.EventType == AdEventType.LoadRequested && item.Data.AdUnitId == "low");
                TestAssert.That(shown.TargetReady == null && shown.BaseReady == true && scene.Loader.Requests.Count == 3 &&
                    scene.Show() && scene.Presenter.Requests.Last().AdUnitId == "low" &&
                    scene.Events.Events.Last(item => item.EventType == AdEventType.ShowSubmitted).Data.LoadId == load.Data.LoadId,
                    "展示高估值基准后丢失了梯度库存.");
            }
        }
    }
}
