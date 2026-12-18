using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>通过真实选档和备货流程复核先预测、后上探及异步换轮.</summary>
    internal static class AdProbePredictionTest
    {
        /// <summary>同一批实收下切换预测档, 只有判定价可向上跨档时才允许发 H.</summary>
        internal static void PriceBands()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                // 末价 C=5.6, 判定价 S=7. 预测档已达到或超过 S 时保留 N 和额度.
                VerifyBands(format, 6, 8, 6.5, 5.6, 2, 3, "PriceDecay");
                VerifyBands(format, 7, 8, 6.5, 5.6, 3, 3, "SameTier");
                VerifyBands(format, 11, 8, 6.5, 5.6, 4, 4, "BelowNormal");
                VerifyBands(format, 16, 8, 6.5, 5.6, 5, 5, "TopTier");

                // S=15 对应档号 5, P=7 对应档号 3, 只可上探至 4. 失败应回到 3, 不能按 C=12 回到 4.
                VerifyBands(format, 7, 20, 15, 12, 3, 4, "PriceDecay");
                VerifyBands(format, 0, 20, 15, 12, 2, 3, "PriceDecay");
            }
        }

        /// <summary>在公开入口提交三次已结算展示, 确认目标、两次请求、额度和点位共用冻结结果.</summary>
        /// <param name="format">当前测试的广告格式.</param>
        /// <param name="prediction">第三次关闭后模型输出的 P.</param>
        /// <param name="first">最早展示实收 A.</param>
        /// <param name="middle">中间展示实收 B.</param>
        /// <param name="last">最近展示实收 C.</param>
        /// <param name="normal">由 P 查出的常规档 N.</param>
        /// <param name="target">实际采用的首档.</param>
        /// <param name="reason">采用或跳过上探的原因.</param>
        private static void VerifyBands(AdFormat format, double prediction, double first, double middle, double last,
            int normal, int target, string reason)
        {
            using var game = new ProbeGame();
            string[] ids = ["base", "p5", "p15", "p25", "p35"];
            double[] boundaries = [6.856, 10.1298, 13.1969];
            if (format == AdFormat.INTER)
            {
                game.Config.InterstitialIds = ids;
                game.Config.InterstitialBoundaries = boundaries;
            }
            else
            {
                game.Config.RewardedIds = ids;
                game.Config.RewardedBoundaries = boundaries;
            }

            // 前三次都请求最低梯度, 对局关闭后用指定 P 选下一档. 额外调用会导致计数错误.
            var probe = format == AdFormat.INTER ? game.Config.InterstitialProbe : game.Config.RewardedProbe;
            probe.Enabled = true;
            probe.ConfirmAscendingFloors = country => country == "US";
            var calls = 0;
            game.Config.Model = _ => Task.FromResult<double?>(++calls == 4 ? prediction : 6);
            game.Start();
            game.Flow.OnAdLoaded(format, "base");
            game.Play(format, "p5", first);
            game.Play(format, "p5", middle);
            game.Play(format, "p5", last);

            var row = game.Decision(format);
            var isProbe = target > normal;
            TestAssert.That(calls == 4 && game.Reads == 4 && Equals(row["selection_reason"], reason) &&
                Equals(row["is_probe"], isProbe ? 1L : 0L) && Equals(row["reference_ecpm"], prediction) &&
                Equals(row["ecpm_lag_1"], last) && Equals(row["probe_ecpm"], last * 1.25) &&
                Equals(row["normal_tier"], (long)normal) && Equals(row["target_tier"], (long)target) &&
                game.Loader.Requests.Last() == (format, ids[target - 1]), $"预测选档错误, format={format}, P={prediction}, C={last}.");
            TestAssert.That(AdsManager.Statistics.Read(format).Probe.Starts.Count == (isProbe ? 1 : 0),
                "相同、低于常规或最高档时错误消耗额度.");

            // 首档在途时手动补货不能提前请求后备. 明确失败后同轮只允许 H 回 N 或 N 退一档.
            var second = isProbe ? normal : normal - 1;
            var count = game.Loader.Requests.Count;
            TestAssert.That(!AdsManager.TryPreloadInterstitial() && !AdsManager.TryPreloadRewarded() &&
                game.Loader.Requests.Count == count, "首档在途时并发发单.");
            game.Flow.OnAdLoadFailed(format, ids[target - 1]);
            game.Flow.OnAdLoadFailed(format, ids[second - 1]);
            var requests = game.Rows.Where(item => item.Name == "ls_ad_request" &&
                Equals(item.Data["decision_id"], row["decision_id"])).Select(item => item.Data).ToArray();
            TestAssert.That(requests.Length == 2 && Equals(requests[1]["actual_tier"], (long)second) &&
                Equals(requests[1]["load_reason"], isProbe ? "ProbeNormal" : "LowerTier") &&
                requests.All(item => Equals(item["predicted_value"], prediction)) && game.Loader.Requests.Count == count + 1 &&
                calls == 4 && game.Reads == 4 && AdsManager.Statistics.Read(format).Probe.Starts.Count == (isProbe ? 1 : 0),
                "后备档重算预测、重复计次或超过两笔梯度请求.");
        }

        /// <summary>等待模型时不复核上探库存, 返回后按当下时间检查冻结历史, 失效或异常保留常规路径.</summary>
        internal static void AwaitPrediction()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            foreach (var mode in new[] { "valid", "expired", "disabled", "invalid", "failed" })
            {
                using var scene = new ProbeScenario(format);
                var pending = new TaskCompletionSource<double?>();
                scene.PendingPrice = pending.Task;
                var checks = 0;
                scene.Options.ConfirmAscendingFloors = country =>
                {
                    checks++;
                    return country == "US";
                };
                scene.CloseThird();
                TestAssert.That(checks == 0 && scene.Predictions == 2 && scene.Loader.Requests.Count == 2 &&
                    scene.Stats.Read(format).Probe.Starts.Count == 0, "异步预测尚未返回就评估上探或发出了梯度.");

                // 已冻结的国家应继续用于本轮. 时间和动态开关则要在真正采用前再次检查.
                scene.Country = "JP";
                scene.Offset = mode == "expired" ? 1800001 : 1800000;
                if (mode == "disabled")
                    scene.Options.Enabled = false;
                if (mode == "failed")
                    pending.SetException(new InvalidOperationException("模拟异步预测失败."));
                else
                    pending.SetResult(mode == "invalid" ? double.NaN : 6);

                var data = scene.Decision.Data;
                var fallback = mode is "failed" or "invalid";
                TestAssert.That(scene.Predictions == 2 && data.DecisionSummary.DecisionCountry == "US" &&
                    data.DecisionSummary.ReferenceEcpm.Equals(fallback ? 5.6 : 6) && data.PredictedEcpm.HasValue != fallback &&
                    data.DecisionSummary.IsProbe == (mode == "valid") && scene.HighRequests == (mode == "valid" ? 1 : 0) &&
                    scene.Stats.Read(format).Probe.Starts.Count == scene.HighRequests && scene.Loader.Requests.Count == 3,
                    $"等待模型后错误覆盖已有决策、窗口或额度, mode={mode}.");
            }
        }

        /// <summary>预测期间用 Base 垫播并完成下一轮, 旧结果返回后不得启动上探或覆盖新需求.</summary>
        internal static void StalePrediction()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                using var scene = new ProbeScenario(format);
                var pending = new TaskCompletionSource<double?>();
                scene.PendingPrice = pending.Task;
                scene.CloseThird();
                TestAssert.That(scene.Show(), "等待模型时无法使用已就绪的 Base.");
                var baseline = scene.Presenter.Requests.Last();
                TestAssert.That(baseline.AdUnitId == "base", "等待模型时消耗了其他梯度.");
                baseline.OnDisplayed();
                baseline.OnRevenuePaid(0.010, "network", "exact");
                scene.PendingPrice = null;
                baseline.OnAdClosed();

                // 新一轮已经采用价格. 旧轮即使原本满足连跌, 也不能再查询库存或写入频控.
                var latest = scene.Decision.Data.DecisionId;
                pending.SetResult(6);
                TestAssert.That(scene.Decision.Data.DecisionId == latest && scene.HighRequests == 0 &&
                    scene.Predictions == 3 && scene.Stats.Read(format).Probe.LastStart == null &&
                    scene.Events.Events.Count(row => row.EventType == AdEventType.DecisionSelected) == 2,
                    "迟到预测产生了额外决策或上探.");
            }
        }
    }
}
