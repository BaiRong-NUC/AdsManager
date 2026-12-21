using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdPreloadFlowTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 用激励验证展示和补货.
        private static readonly AdFlowConfig Config = new(["base", "middle", "high"], rewardedBoundaries: [2]); // 两个有效价格区间.

        /// <summary>预测未返回时先准备基准, 每次关闭后只推理一次.</summary>
        internal static void OncePerRound()
        {
            var pending = new TaskCompletionSource<double?>();
            var calls = 0;
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Config, loader, presenter, (_, _) => true,
                _ => ++calls == 1 ? pending.Task : Task.FromResult<double?>(2));

            // 重复初始化期间不等待模型, 异步结果返回后只追加一个目标.
            flow.PreloadOnSdkReady();
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Single().AdUnitId == "base", "等待预测时应只发一次基准.");
            pending.SetResult(1);
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(calls == 1 && flow.TryShowRewarded("first", null), "目标在途时应能展示基准.");

            // 基准关闭后改选高档. 旧中档仍在途时即使先收到迟到收益、主动预加载也只能补基准.
            var show = presenter.Requests.Single();
            show.OnDisplayed();
            show.OnAdClosed();
            show.OnRevenuePaid(0.0245, "network", "exact");
            TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Select(item => item.AdUnitId).SequenceEqual(["base", "middle", "base"]),
                "旧梯度仍在途时并发加载了新梯度.");
            flow.OnAdLoadFailed(Format, "middle");
            flow.OnAdLoadFailed(Format, "middle");
            TestAssert.That(calls == 2 && loader.Requests.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", "middle", "base", "high" }),
                "加载失败或迟到回调触发额外推理或发单.");

            // 基准仍有库存时用掉高档, 下一轮只补高档.
            flow.OnAdLoaded(Format, "base");
            flow.TryPreloadRewarded();
            flow.OnAdLoaded(Format, "high");
            TestAssert.That(flow.TryShowRewarded("high", null) && presenter.Requests.Last().AdUnitId == "high", "未优先使用高档.");
            presenter.Requests.Last().OnAdClosed();
            TestAssert.That(calls == 3 && loader.Requests.Count == 5 && loader.Requests.Last().AdUnitId == "high", "重复补充已有基准.");
        }

        /// <summary>仅退相邻一档并保留预测来源, 退到基准时只复用基准自己的退避任务.</summary>
        internal static void LowerAfterFailure()
        {
            foreach (var fallback in new[] { false, true })
            {
                // 高档失败后应立即改发中档, 重复的高档回调不能再次退档.
                using var clock = new ManualScheduler();
                var config = new AdFlowConfig(["base", "low", "middle", "high"], rewardedBoundaries: [1, 2]);
                var loader = new RecordingAdLoader();
                var sink = new RecordingAdEventSink();
                var presenter = new RecordingAdPresenter();
                using var flow = new AdFlow(config, loader, presenter, (_, _) => true,
                    _ => Task.FromResult<double?>(7), clock, new AdTracker(sink));
                flow.PreloadOnSdkReady();
                flow.OnAdLoadFailed(Format, "high");
                flow.OnAdLoadFailed(Format, "high");
                var loads = sink.Events.Where(item => item.EventType == AdEventType.LoadRequested).Select(item => item.Data).ToArray();
                TestAssert.That(loads.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", "high", "middle" }) &&
                    loads[0].PredictedEcpm == null && loads[2].PredictedEcpm.Equals(7d) && loads[2].LoadReason == AdLoadReason.LowerTier &&
                    loads[2].TargetTier == (AdTier)4 && loads[2].ActualTier == (AdTier)3 && loads[2].LoadId != loads[1].LoadId,
                    "退档顺序或预测来源错误.");

                // 中档失败时基准仍在途, 只有基准也失败并到达退避时间才可再次发单.
                if (fallback)
                {
                    flow.OnAdLoadFailed(Format, "middle");
                    flow.OnAdLoadFailed(Format, "base");
                    TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == 3, "退至基准重复发单.");
                    clock.AdvanceBy(TimeSpan.FromSeconds(2));
                    TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().AdUnitId == "base", "基准退避或旧目标取消错误.");
                }
                else
                    flow.OnAdLoaded(Format, "middle");

                // 两条路径都让基准就绪, 核对实际消费的加载批次和本轮首次选档.
                flow.OnAdLoaded(Format, "base");
                TestAssert.That(flow.TryShowRewarded("slot", null), "未能使用降档后的库存.");
                var show = sink.Events.Single(item => item.EventType == AdEventType.ShowSubmitted).Data;
                var load = sink.Events.Single(item => item.EventType == AdEventType.LoadSucceeded && item.Data.LoadId == show.LoadId).Data;
                TestAssert.That(show.TargetTier == (AdTier)4 && show.ActualTier == (fallback ? AdTier.Base : (AdTier)3) &&
                    show.IsFallback == fallback && show.DecisionId == loads[1].DecisionId && load.DecisionId == show.DecisionId &&
                    sink.Events.Single(item => item.EventType == AdEventType.DecisionResolved).Data.TargetAvailable == false,
                    "实际展示覆盖了原始目标或错误归属兜底.");
            }
        }

        /// <summary>跨轮和退出后返回的旧结果均不得触发新加载.</summary>
        internal static void StaleResults()
        {
            foreach (var stop in new[] { false, true })
            {
                // 首轮一直等待, 分别模拟退出和先使用基准的情况.
                var pending = new TaskCompletionSource<double?>();
                var calls = 0;
                var loader = new RecordingAdLoader();
                var presenter = new RecordingAdPresenter();
                var flow = new AdFlow(Config, loader, presenter, (_, _) => true,
                    _ => ++calls == 1 ? pending.Task : Task.FromResult<double?>(1));
                flow.PreloadOnSdkReady();
                if (stop)
                    flow.Dispose();
                if (!stop)
                {
                    flow.OnAdLoaded(Format, "base");
                    TestAssert.That(flow.TryShowRewarded("slot", null), "预测未返回时不能阻塞基准.");
                    presenter.Requests.Single().OnAdClosed();
                }

                // 最后返回首轮高价, 不得覆盖次轮中档或重新启动已停止的流程.
                pending.SetResult(10);
                if (!stop)
                    flow.Dispose();
                TestAssert.That(loader.Requests.Count == (stop ? 1 : 3) && loader.Requests.All(item => item.AdUnitId != "high"), "旧预测未失效.");
            }
        }

        /// <summary>覆盖十个插屏梯度及所有下界.</summary>
        internal static void Bands()
        {
            // 除前两个示例分界外均为测试值, 不写入业务配置.
            double[] boundaries = [6.856, 10.1298, 12, 15, 20, 30, 40, 50, 60];
            var ids = Enumerable.Range(0, 10).Select(index => $"P{5 + index * 10}").Prepend("base").ToArray();
            var config = new AdFlowConfig(interstitialIds: ids, interstitialBoundaries: boundaries);
            foreach (var price in boundaries.Prepend(0).Append(7).Append(1000))
            {
                // 区间左闭右开, 基准不占价格梯度.
                var loader = new RecordingAdLoader();
                var sink = new RecordingAdEventSink();
                using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true,
                    input => Task.FromResult<double?>(input.Format == AdFormat.INTER ? price : null), tracker: new AdTracker(sink));
                flow.PreloadOnSdkReady();
                var index = 1 + boundaries.Count(boundary => price >= boundary);
                var expected = ids[index];
                // 对照实际单元、数字档位和决策快照, 避免基准导致区间错位.
                var selected = sink.Events.Single(item => item.EventType == AdEventType.DecisionSelected).Data;
                var candidate = selected.PredictionInput.Candidates[index];
                TestAssert.That(selected.TargetTier == (AdTier)(index + 1) && candidate.Tier == index + 1
                    && candidate.AdUnitId == expected && candidate.LowerBound.Equals(index == 1 ? 0d : boundaries[index - 2]),
                    "数字档位或分界与候选不一致.");
                TestAssert.That(loader.Requests.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", expected }), $"价格 {price} 映射错误.");
            }
        }

        /// <summary>无有效配置或价格时只请求基准.</summary>
        internal static void InvalidPrediction()
        {
            // 缺失、负数、非有限和失败任务都不能按零价处理.
            VerifyBase(Config, null);
            VerifyBase(Config, _ => throw new InvalidOperationException("模拟预测失败."));
            foreach (var price in new double?[] { null, -1, double.NaN, double.PositiveInfinity })
                VerifyBase(Config, _ => Task.FromResult(price));

            // 无效区间不能执行模型.
            var calls = 0;
            foreach (var values in new double[][] { null, [1], [2, 2], [2, 1], [0, 1], [1, double.NaN], [1, double.PositiveInfinity] })
                VerifyBase(new AdFlowConfig(["base", "low", "middle", "high"], rewardedBoundaries: values), _ => Task.FromResult<double?>(++calls));
            TestAssert.That(calls == 0, "无效配置调用了模型.");
        }

        /// <summary>核对回退时唯一的加载请求.</summary>
        /// <param name="config">测试配置.</param>
        /// <param name="model">可选预测函数.</param>
        private static void VerifyBase(AdFlowConfig config, AdTierModel model)
        {
            var loader = new RecordingAdLoader();
            using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true, model);
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Single().AdUnitId == "base", "回退时应只加载基准.");
        }

        /// <summary>恢复跨单元序列, 即使未开启外部采集也能获得完整输入.</summary>
        internal static void RestoreLocalHistory()
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                // 按顺序记录 11 次不同单元的价格, 第一笔应被移出窗口.
                var store = new AdStatisticsFileStore(directory.FullName);
                using (var sink = new AdStatisticsSink(store))
                {
                    var tracker = new AdTracker(sink);
                    for (var index = 0; index <= 10; index++)
                    {
                        var data = new AdEventData { ShowId = tracker.NewShowId(), AdUnitId = index % 2 == 0 ? "base" : "high" };
                        tracker.Track(AdEventType.ShowSubmitted, Format, data);
                        tracker.Track(AdEventType.ShowSucceeded, Format, data);
                        data.RevenueId = tracker.NewRevenueId();
                        data.RevenueUsd = index / 1000d;
                        tracker.Track(AdEventType.RevenuePaid, Format, data);
                    }
                }

                // 重新打开真实摘要, 捕获模型入口的固定数据和序列信息.
                using var reader = new AdStatisticsSink(store);
                var config = new AdFlowConfig(["base", "middle"])
                {
                    Statistics = reader,
                    ModelContext = () => new AdModelContext
                    {
                        Country = "US", DeviceBrand = "test", OsVersion = "14.2", Language = "en", InstallDays = 4,
                        ActiveDays7D = 3, SessionSeconds = 40, TodayPlayTime = 60
                    }
                };
                AdTierModelInput input = null;
                using var flow = new AdFlow(config, new RecordingAdLoader(), new RecordingAdPresenter(), (_, _) => true,
                    features => TestPrices.First(input = features));
                TestAssert.That(input.Format == Format && input.Country == "US" && input.DeviceBrand == "test" && input.OsVersion == "14" &&
                    input.Language == "en" && input.InstallDays == 4 && input.ActiveDays7D == 3 && input.SessionSeconds == 40 && input.TodayPlayTime == 60,
                    "宿主输入不完整.");
                TestAssert.That(input.LastEcpm.Equals(10d) && input.SecondEcpm.Equals(9d) && input.ThirdEcpm.Equals(8d) && input.MeanLast3Ecpm.Equals(9d) &&
                    input.MeanLast10Ecpm.Equals(5.5) && input.StdLast10Ecpm.Equals(Math.Sqrt(8.25)) && input.SecondsSinceLast >= 0 &&
                    input.SessionAdCount == 0 && input.TodayAdCount == 11 && input.HistoryAdCount == 11 && reader.Read(AdFormat.INTER).Paid == 0,
                    "价格窗口或跨会话计数不正确.");
            }
            finally
            {
                // 仅清理本次测试生成的文件.
                File.Delete(Path.Combine(directory.FullName, Format + ".json"));
                directory.Delete();
            }
        }
    }
}
