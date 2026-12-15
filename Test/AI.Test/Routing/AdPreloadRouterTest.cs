using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Adapters.Runtime.Statistics;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Tests.AI.Test.Routing
{
    internal static class AdPreloadRouterTest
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

            // 基准关闭后改选高档, 迟到的旧中档和收益不能改变当前结果.
            var show = presenter.Requests.Single();
            show.OnDisplayed();
            show.OnAdClosed();
            show.OnRevenuePaid(0.0245, "network", "exact");
            flow.OnAdLoaded(Format, "middle");
            TestAssert.That(!flow.TryShowRewarded("stale", null), "不得展示已退出的中档.");
            flow.OnAdLoadFailed(Format, "high");
            TestAssert.That(calls == 2 && loader.Requests.Select(item => item.AdUnitId).SequenceEqual(new[] { "base", "middle", "base", "high" }),
                "加载失败或迟到回调触发额外推理或发单.");

            // 基准仍有库存时用掉高档, 下一轮只补高档.
            flow.OnAdLoaded(Format, "base");
            flow.TryPreloadRewarded();
            flow.OnAdLoaded(Format, "high");
            TestAssert.That(flow.TryShowRewarded("high", null) && presenter.Requests.Last().AdUnitId == "high", "未优先使用高档.");
            presenter.Requests.Last().OnAdClosed();
            TestAssert.That(calls == 3 && loader.Requests.Count == 6 && loader.Requests.Last().AdUnitId == "high", "重复补充已有基准.");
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

                // 最后返回首轮高价, 不得覆盖次轮中档或已释放的路由.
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
                using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true,
                    input => Task.FromResult<double?>(input.Format == AdFormat.INTER ? price : null));
                flow.PreloadOnSdkReady();
                var expected = ids[1 + boundaries.Count(boundary => price >= boundary)];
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
                    Samples = new AdSampleSource
                    {
                        Environment = () => new AdEnvironment { Country = "US", DeviceBrand = "test", OsVersion = "14.2", Language = "en", InstallDays = 4 },
                        Player = () => new AdPlayerSnapshot { ActiveDays7D = 3, SessionSeconds = 40, TodayPlayTime = 60 }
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
