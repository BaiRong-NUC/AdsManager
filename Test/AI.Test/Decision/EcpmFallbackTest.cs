using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    /// <summary>按真实统计事件建立历史, 只向模拟加载器与内存接收器输出.</summary>
    internal static class EcpmFallbackTest
    {
        /// <summary>检查冷启动、最新展示待结算和上次已结算零价.</summary>
        internal static void Settlement()
        {
            var predictor = new EcpmPredictor(EcpmModelReader.Read(EcpmModelAsset.Read()));
            AdTierModel model = input => Task.FromResult(predictor.Predict(input));
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 无历史或只有未结算展示时必须只备 Base. 之前有有效收入才能借用同格式末价.
                Verify(format, [], model, "NoHistory", null);
                Verify(format, [null], model, "PendingRevenue", null);
                Verify(format, [8, null], model, "PendingRevenue", 8);
                Verify(format, [0, null], model, "PendingRevenue", 0);
            }
        }

        /// <summary>在相同冻结末价下模拟缺模型、非法结果和异步任务失败.</summary>
        internal static void Failures()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                Verify(format, [8], null, "NoModel", 8);
                foreach (var value in new double?[] { null, -1d, double.NaN, double.PositiveInfinity })
                    Verify(format, [8], _ => Task.FromResult(value), "InvalidPrice", 8);

                // 任务失败要保留输入和参考价, 请求上不能把回退价当作新预测值.
                Verify(format, [8], _ => Task.FromException<double?>(new InvalidOperationException("模拟推理失败.")),
                    "PredictionFailed", 8);
            }
        }

        /// <summary>按历史顺序确认展示和收益, 核对正式决策及实际发单.</summary>
        /// <param name="format">本轮使用的广告格式.</param>
        /// <param name="prices">从旧到新的实收价格, 空值表示待结算.</param>
        /// <param name="model">模拟或真实的模型入口.</param>
        /// <param name="reason">预期回退原因.</param>
        /// <param name="reference">预期采用的参考价, 空值表示无价格只用 Base.</param>
        private static void Verify(AdFormat format, double?[] prices, AdTierModel model, string reason, double? reference)
        {
            using var statistics = new AdStatisticsSink();
            var events = new RecordingAdEventSink();
            var tracker = new AdTracker(statistics, events);
            AdProbePolicyTest.Record(tracker, format, prices);
            var units = new[] { "base", "low", "high" };
            var config = format == AdFormat.INTER
                ? new AdFlowConfig(interstitialIds: units, interstitialBoundaries: [6.856])
                : new AdFlowConfig(rewardedIds: units, rewardedBoundaries: [6.856]);
            config.Statistics = statistics;

            // 启动后核对三处口径, 回退价仅用于查档, 埋点保留真实来源.
            var loader = new RecordingAdLoader();
            using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true, model, tracker: tracker);
            flow.PreloadOnSdkReady();
            var decision = events.Events.Single(row => row.EventType == AdEventType.DecisionSelected).Data;
            var expected = !reference.HasValue ? "base" : reference < 6.856 ? "low" : "high";
            TestAssert.That(decision.SelectionReason == reason && Nullable.Equals(decision.DecisionSummary.ReferenceEcpm, reference) &&
                loader.Requests.Last() == (format, expected) && loader.Requests.Count == (reference.HasValue ? 2 : 1) &&
                events.Events.Where(row => row.EventType == AdEventType.LoadRequested).All(row => row.Data.PredictedEcpm == null),
                $"回退原因、参考价或发单异常, format={format}, reason={reason}, expected={expected}.");
        }
    }
}
