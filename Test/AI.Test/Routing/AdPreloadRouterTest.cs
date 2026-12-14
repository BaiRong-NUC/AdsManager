using System;
using System.IO;
using System.Linq;
using LSFramework.Ads.Adapters.Runtime.Decision;
using LSFramework.Ads.Adapters.Runtime.Statistics;
using LSFramework.Ads.Statistics;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Routing
{
    internal static class AdPreloadRouterTest
    {
        private const AdFormat Format = AdFormat.REWARDED;
        private static readonly AdFlowConfig Config = new(new[] { "base", "middle", "high" });

        /// <summary>首轮推理和目标加载都可能很慢. 基准可以先备货和展示, 真实成功后直接采用预推的中档.</summary>
        internal static void PendingTargetAndWarmBranch()
        {
            // 开始模型推理, SDK 就绪后只有基准可发单. 点击不等待未完成的任务.
            var model = new ControlledModel();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Config, loader, presenter, (_, _) => true, model);
            flow.PreloadOnSdkReady();
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0].AdUnitId == "base", "推理未结束时只加载基准一次.");
            model.First.SetResult(AdTier.Middle);
            TestAssert.That(model.Calls == 3 && loader.Requests.Count == 2 && loader.Requests[1].AdUnitId == "middle",
                "当前目标提交后应预推成败两支, 候选不能请求广告.");

            // 中档仍在途, 玩家先使用已就绪的基准. 关闭后只补基准, 不提前确认中档结果.
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(flow.TryShowRewarded("first", null) && presenter.Requests[0].AdUnitId == "base", "目标在途应可用基准.");
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(model.Calls == 3 && loader.Requests.Count == 3 && loader.Requests[2].AdUnitId == "base",
                "关闭只补基准, 不应猜测原目标失败.");

            // 迟到中档成功命中之前的预测. 中档已有缓存, 即使基准仍在途也可立即展示.
            flow.OnAdLoaded(Format, "middle");
            TestAssert.That(model.Calls == 7 && loader.Requests.Count == 3, "只展开命中的后继, 复用中档缓存.");
            TestAssert.That(flow.TryShowRewarded("next", null) && presenter.Requests[1].AdUnitId == "middle", "应优先使用缓存的决策档.");
            presenter.Requests[1].OnAdClosed();
            TestAssert.That(loader.Requests.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", "middle", "base", "middle" }),
                "模型继续选中档时只补中档, 全程不请求高档.");
        }

        /// <summary>确认真实失败档、展示档和迟到收益的归属, 旧输入下的慢候选不能覆盖新结果.</summary>
        internal static void FailureRevenueAndStaleDecision()
        {
            // 首轮选中档. 模型已收到设备和上次真实收益, 但后台假设不能写入存储.
            var model = new ControlledModel { DelayFailure = true };
            var history = new MemoryRuntime();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var statistics = new AdStatisticsSink();
            var tracker = new AdTracker(statistics);
            var config = new AdFlowConfig(new[] { "base", "middle", "high" }) { Statistics = statistics };

            // 先产生一笔基准收益和一笔高档收益, 验证模型只使用前者.
            SeedRevenue(tracker, "base", AdTier.Base, 0.008);
            SeedRevenue(tracker, "high", AdTier.High, 0.090);
            using var flow = new AdFlow(config, loader, presenter, (_, _) => true, model, history, tracker: tracker);
            var input = model.LastInput;
            TestAssert.That(input.Format == Format && input.TierCount == 3 && input.Device == "test-device" &&
                input.PreviousTarget == null && !input.TargetAvailable && input.LastEcpm.Equals(8d) && history.Saves == 0,
                "首轮输入应包含该格式的档数、设备与真实历史.");
            model.First.SetResult(AdTier.Middle);
            flow.PreloadOnSdkReady();
            flow.OnAdLoadFailed(Format, "middle", "no fill");
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(history.History.LastFailedTier == 2 && history.History.FailureReason == "no fill", "失败须归到实际中档.");

            // 使用基准后关闭, 等候慢失败分支期间可以立即补基准. 收益晚于关闭并且重复投递.
            TestAssert.That(flow.TryShowRewarded("fallback", null), "基准应可展示.");
            var show = presenter.Requests[0];
            show.OnDisplayed();
            show.OnAdClosed();
            show.OnRevenuePaid(0.0245, "network", "exact");
            show.OnRevenuePaid(1, "duplicate", "exact");
            var current = statistics.Read(Format);
            var opportunity = current.Opportunities.Single(row => row.Placement == "fallback");
            TestAssert.That(opportunity.TargetTier == AdTier.Middle && opportunity.Fallbacks == 1 &&
                history.History.LastDisplayedTier == 1 && current.Baseline("base").Count == 2 &&
                model.LastInput.LastEcpm.Equals(24.5) && model.LastInput.PreviousActualTier == AdTier.Base &&
                model.LastInput.Statistics.Lifetime.Paid == 3 && input.SecondsSinceLast >= 0 &&
                input.Baseline.Count == 1 && input.LastEcpm.Equals(8d),
                "待补货时到达的收益应只记一次, 属于中档决策下的基准展示.");

            // 新收益使模型改选基准. 旧推理迟到返回高档, 不能触发高档网络请求.
            model.Failure.SetResult(AdTier.High);
            TestAssert.That(loader.Requests.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", "middle", "base" }),
                "旧分支必须失效, 基准作为两种角色只能发一次请求.");
        }

        /// <summary>在选档前产生一笔已确认的历史展示和收益.</summary>
        /// <param name="tracker">共享采集器.</param>
        /// <param name="unit">实际单元.</param>
        /// <param name="tier">实际档位.</param>
        /// <param name="usd">单次收益.</param>
        private static void SeedRevenue(AdTracker tracker, string unit, AdTier tier, double usd)
        {
            // 每次历史展示使用独立的机会和收益 ID.
            var data = new AdEventData { ShowId = tracker.NewShowId(), ActualTier = tier, AdUnitId = unit };
            tracker.Track(AdEventType.ShowRequested, Format, data);
            tracker.Track(AdEventType.ShowSubmitted, Format, data);
            tracker.Track(AdEventType.ShowSucceeded, Format, data);

            // 收益晚于展示确认, 进入对应实际单元窗口.
            data.RevenueId = tracker.NewRevenueId();
            data.RevenueUsd = usd;
            tracker.Track(AdEventType.RevenuePaid, Format, data);
        }

        /// <summary>退出后已在执行的模型即使返回, 也不能向已释放的平台发请求.</summary>
        internal static void StoppedPendingInference()
        {
            // 延迟首轮模型到会话退出后完成, 只有退出前的基准请求有效.
            var model = new ControlledModel();
            var loader = new RecordingAdLoader();
            var flow = new AdFlow(Config, loader, new RecordingAdPresenter(), (_, _) => true, model);
            flow.PreloadOnSdkReady();
            flow.Dispose();
            model.First.SetResult(AdTier.High);
            TestAssert.That(model.Calls == 1 && loader.Requests.Count == 1, "退出后不得展开分支或加载高档.");
        }

        /// <summary>使用真实文件启动两次, 验证各格式历史隔离以及原位覆盖后可以恢复.</summary>
        internal static void RestoreLocalHistory()
        {
            var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                // 首次运行没有历史. 让中档失败后用基准展示, 收益到达后覆盖同一文件.
                var runtime = new AdDecisionRuntime(directory);
                var presenter = new RecordingAdPresenter();
                var store = new AdStatisticsFileStore(Path.Combine(directory, "AdsStatistics"));
                var config = new AdFlowConfig(new[] { "base", "middle", "high" });
                using (var statistics = new AdStatisticsSink(store))
                {
                    config.Statistics = statistics;
                    using var first = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                        runtime: runtime, tracker: new AdTracker(statistics));
                    first.PreloadOnSdkReady();
                    first.OnAdLoaded(Format, "base");
                    first.OnAdLoadFailed(Format, "middle", "no fill");
                    TestAssert.That(first.TryShowRewarded("fallback", null), "中档失败应可使用基准.");
                    presenter.Requests[0].OnDisplayed();
                    presenter.Requests[0].OnRevenuePaid(0.012, "sample", "exact");
                    presenter.Requests[0].OnAdClosed();
                }

                // 重新构造环境和模型, 用首轮的真实文件决定新进程的首批请求.
                var restored = new AdDecisionRuntime(directory);
                var snapshot = restored.Read(Format);
                using var reader = new AdStatisticsSink(store);
                config.Statistics = reader;
                var baseline = reader.Read(Format).Baseline("base");
                TestAssert.That(snapshot.LastFailedTier == 2 && baseline.LastEcpm.Equals(12d) &&
                    baseline.LastNetwork == "sample" && restored.Read(AdFormat.INTER) == null &&
                    reader.Read(AdFormat.INTER).Baseline("base") == null &&
                    !File.ReadAllText(Path.Combine(directory, Format + ".json")).Contains("LastEcpm"),
                    "决策状态和收益应分别恢复, 格式间不能串用.");
                TestAssert.That(snapshot.LastDisplayTarget == 2 && snapshot.LastLoadTarget == 2 &&
                    snapshot.LastRequestedTier == 2 && !snapshot.LastLoadSucceeded, "历史应能区分失败的中档请求和成功的基准展示.");
                var loader = new RecordingAdLoader();
                using var second = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true,
                    runtime: restored, tracker: new AdTracker(reader));
                second.PreloadOnSdkReady();
                TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0].AdUnitId == "base", "重启后应根据中档失败选基准.");
            }
            finally
            {
                // 仅清理本场景创建的两份独立历史.
                var statsDirectory = Path.Combine(directory, "AdsStatistics");
                File.Delete(Path.Combine(statsDirectory, Format + ".json"));
                if (Directory.Exists(statsDirectory))
                    Directory.Delete(statsDirectory);
                File.Delete(Path.Combine(directory, Format + ".json"));
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory);
                }
            }
        }

        /// <summary>基准仍就绪且玩家用掉中档时, 只请求模型选中的中档.</summary>
        internal static void RefillMiddleWithReadyBase()
        {
            // 模型在中档成功后再次选择中档. 先让基准和中档都就绪.
            var model = new ControlledModel();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Config, loader, presenter, (_, _) => true, model);
            model.First.SetResult(AdTier.Middle);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoaded(Format, "middle");
            TestAssert.That(flow.TryShowRewarded("reward", null) && presenter.Requests[0].AdUnitId == "middle", "两档就绪应先用中档.");

            // 展示关闭后只缺模型选中的中档. 下次点击可立即取走保留的基准.
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests.Select(request => request.AdUnitId).SequenceEqual(new[] { "base", "middle", "middle" }),
                "基准仍在时只补本轮中档.");
            TestAssert.That(flow.TryShowRewarded("next", null) && presenter.Requests[1].AdUnitId == "base", "应能复用保留的基准.");
        }

        /// <summary>中档还有缓存时切到高档, 高档未就绪仍只展示基准, 迟到收益归原会话.</summary>
        internal static void HighSelectsOnlyHighOrBase()
        {
            // 中档在途时先使用基准. 玩家结束本次展示后中档才成功, 模型的成功分支选择高档.
            var model = new ControlledModel { OnSuccess = AdTier.High };
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var history = new MemoryRuntime();
            using var statistics = new AdStatisticsSink();
            var config = new AdFlowConfig(new[] { "base", "middle", "high" }) { Statistics = statistics };
            using var flow = new AdFlow(config, loader, presenter, (_, _) => true, model, history,
                tracker: new AdTracker(statistics));
            model.First.SetResult(AdTier.Middle);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(flow.TryShowRewarded("old", null), "中档在途时应可使用基准.");
            var first = presenter.Requests[0];
            first.OnDisplayed();
            first.OnAdClosed();
            flow.OnAdLoaded(Format, "middle");
            TestAssert.That(loader.Requests[3].AdUnitId == "high", "只有成功分支选高时才应请求高档.");

            // 目前只有中档就绪. 本轮高档和基准均在途, 点击必须立即失败. 基准回调后可立即展示.
            TestAssert.That(!flow.TryShowRewarded("empty", null), "本轮不应使用遗留的中档.");
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(flow.TryShowRewarded("new", null) && presenter.Requests[1].AdUnitId == "base", "高档在途应直接使用基准.");
            first.OnRevenuePaid(0.009, "network", "exact");
            var previous = statistics.Read(Format).Opportunities.Single(row => row.Placement == "old");
            TestAssert.That(previous.TargetTier == AdTier.Middle && previous.FallbackUsd.Equals(0.009),
                "新展示期间迟到收益仍归原展示.");
        }

        private sealed class ControlledModel : AdTierModel
        {
            internal TaskCompletionSource<AdTier> First { get; } = new();
            internal TaskCompletionSource<AdTier> Failure { get; } = new();
            internal AdTier OnSuccess { private get; set; } = AdTier.Middle;
            internal bool DelayFailure { private get; set; }
            internal int Calls { get; private set; }
            internal AdTierModelInput LastInput { get; private set; }

            /// <inheritdoc/>
            public override Task<AdTier> PredictAsync(AdTierModelInput input)
            {
                // 首次任务由测试推进. 后续以真实或假设输入生成确定结果, 便于检测错误提交.
                Calls++;
                LastInput = input;
                if (Calls == 1)
                {
                    return First.Task;
                }
                if (DelayFailure && !input.TargetAvailable && input.LastEcpm.Equals(8d))
                {
                    return Failure.Task;
                }
                return Task.FromResult(input.TargetAvailable ? OnSuccess : AdTier.Base);
            }
        }

        private sealed class MemoryRuntime : IAdDecisionRuntime
        {
            public string Device => "test-device";
            internal AdDecisionHistory History { get; private set; } = new(); // 仅保存决策状态.
            internal int Saves { get; private set; }

            /// <inheritdoc/>
            public AdDecisionHistory Read(AdFormat format) => History;

            /// <inheritdoc/>
            public void Save(AdFormat format, AdDecisionHistory history)
            {
                // 仅真实事件应保存, 从快照检查目标和实际档位.
                History = history;
                Saves++;
            }
        }
    }
}
