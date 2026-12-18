using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>从游戏入口验证内置资源、配置优先级和分格式的选档与上报.</summary>
    internal static class EcpmEntryTest
    {
        /// <summary>配置两种格式, 验证启动时共用一次读取, 自定义模型和仅基准场景跳过读取.</summary>
        internal static void Binding()
        {
            var reads = 0;
            // 用计数器包装实际资源, 验证配置解析只在需要预测时读取.
            byte[] ReadAsset()
            {
                reads++;
                return EcpmModelAsset.Read();
            }

            var config = new AdsConfig(["rv"], ["inter"]);
            TestAssert.That(config.ResolveModel(config.BuildFlowConfig(), ReadAsset) == null && reads == 0,
                "仅有基准时读取了模型.");
            config.RewardedIds = ["rv", "rv-low"];
            config.InterstitialIds = ["inter", "inter-low"];
            var flow = config.BuildFlowConfig();
            TestAssert.That(config.ResolveModel(flow, ReadAsset) != null && reads == 1 && flow.LocalModelVersion == "ecpm-v1",
                "双格式内置模型未绑定到同一次启动.");

            // 资源缺失与损坏不能中断初始化, 自定义预测入口继续由宿主提供版本.
            var damaged = config.BuildFlowConfig();
            TestAssert.That(config.ResolveModel(damaged, () => [1, 2, 3]) == null && damaged.LocalModelVersion == "UNKNOWN",
                "损坏资源仍被当作有效模型.");
            var missing = config.BuildFlowConfig();
            TestAssert.That(config.ResolveModel(missing, () => throw new InvalidOperationException("模拟缺失资源.")) == null,
                "缺失资源未降级.");
            config.Model = _ => Task.FromResult<double?>(7);
            var custom = config.BuildFlowConfig();
            TestAssert.That(config.ResolveModel(custom, ReadAsset) == config.Model && reads == 1 && custom.LocalModelVersion == null,
                "自定义模型被覆盖或错误沿用了内置版本.");
        }

        /// <summary>双格式启动后分别结算不同价格, 通过实际请求、决策与快照核对格式隔离和版本.</summary>
        internal static void BothFormats()
        {
            using var game = new ProbeGame();
            game.Config.InterstitialIds = ["i-base", "i-low", "i-high"];
            game.Config.RewardedIds = ["r-base", "r-low", "r-high"];
            game.Config.InterstitialBoundaries = [6.856];
            game.Config.RewardedBoundaries = [15];
            game.Config.Tracking.ModelVersion = "unused-custom";
            game.Start();

            // 重复 Init 只启动一次. 冷启动的每个格式都只加载自己的基准.
            TestAssert.That(game.Reads == 2 && game.Loader.Requests.Count == 2 &&
                game.Loader.Requests.All(item => item.AdUnitId.EndsWith("-base", StringComparison.Ordinal)),
                "双格式冷启动读取或发单次数错误.");
            game.Play(AdFormat.INTER, "i-base", 8);
            game.Play(AdFormat.REWARDED, "r-base", 20);
            CheckPrice(game, AdFormat.INTER, "i-low", 6.660171297990292);
            CheckPrice(game, AdFormat.REWARDED, "r-high", 16.27041855003801);

            // 重启使用持久化的同格式价格, 不能把上次启动的委托或宿主标签带入新运行.
            AdsManager.StopSimulation();
            game.Start();
            CheckPrice(game, AdFormat.INTER, "i-low", 6.660171297990292);
            CheckPrice(game, AdFormat.REWARDED, "r-high", 16.27041855003801);
            var snapshots = game.Rows.Where(row => row.Name == "ls_ad_snapshot").ToArray();
            TestAssert.That(game.Reads == 6 && snapshots.Length == 6 &&
                snapshots.All(row => Equals(row.Data["model_version"], "ecpm-v1")), "重复读取宿主或模型版本未随资源冻结.");
        }

        /// <summary>公开入口下的待结算展示只能借用末价, 迟到收益不能改写已冻结的选档和预测字段.</summary>
        internal static void PendingRevenue()
        {
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                using var game = new ProbeGame();
                if (format == AdFormat.INTER)
                {
                    game.Config.InterstitialIds = ["base", "low", "high"];
                    game.Config.InterstitialBoundaries = [6.856];
                }
                else
                {
                    game.Config.RewardedIds = ["base", "low", "high"];
                    game.Config.RewardedBoundaries = [6.856];
                }
                game.Start();

                // 首笔实收为 8, 模型预测约 6.660 选 low. 第二次确认展示后先关闭, 故意延后收益.
                game.Play(format, "base", 8);
                game.Flow.OnAdLoaded(format, "low");
                var accepted = format == AdFormat.INTER
                    ? AdsManager.TryShowInterstitial("GameWin")
                    : AdsManager.TryShowRewarded("Revive", null);
                TestAssert.That(accepted, "第二次展示未被接受.");
                var session = game.Presenter.Requests.Last();
                session.OnDisplayed();
                session.OnAdClosed();

                // 待结算时按 8 回退到 high, 参考价、模型版本和真实预测字段分别核对.
                var decision = game.Decision(format);
                var request = game.Rows.Last(row => row.Name == "ls_ad_request").Data;
                var snapshot = game.Rows.Last(row => row.Name == "ls_ad_snapshot").Data;
                TestAssert.That(Equals(decision["selection_reason"], "PendingRevenue") &&
                    Equals(decision["reference_ecpm"], 8d) && Equals(request["ad_unit_name"], "high") &&
                    !request.ContainsKey("predicted_value") && Equals(snapshot["model_version"], "ecpm-v1") &&
                    Equals(snapshot["decision_id"], decision["decision_id"]), $"待结算回退或采集错误, format={format}.");

                // 迟到实收会更新统计, 当前决策和在途请求仍使用原来的信息.
                var requests = game.Loader.Requests.Count;
                session.OnRevenuePaid(0.012, "Test", "exact");
                TestAssert.That(game.Reads == 3 && game.Loader.Requests.Count == requests &&
                    Equals(game.Decision(format)["decision_id"], decision["decision_id"]) &&
                    AdsManager.Statistics.Read(format).RecentEcpm.First().Equals(12d), "迟到收益改写了当轮选档或未计入历史.");
            }
        }

        /// <summary>显式关闭本地统计后两个格式均使用基准, 快照单独注明没有统计.</summary>
        internal static void StatisticsDisabled()
        {
            using var game = new ProbeGame();
            game.Config.RewardedIds = ["rv-base", "rv-low"];
            game.Config.InterstitialIds = ["i-base", "i-low"];
            game.Config.Tracking.LocalStatistics = false;
            game.Start();

            // 仍保留模型版本与宿主信息, 不能合成零价或在没有历史的情况下请求梯度.
            var snapshots = game.Rows.Where(row => row.Name == "ls_ad_snapshot").ToArray();
            TestAssert.That(AdsManager.Statistics == null && snapshots.Length == 2 &&
                snapshots.All(row => Equals(row.Data["input_status"], "no_statistics") &&
                    Equals(row.Data["model_version"], "ecpm-v1") && !row.Data.ContainsKey("ecpm_lag_1")) &&
                game.Loader.Requests.Count == 2 && game.Loader.Requests.All(item => item.AdUnitId.EndsWith("-base", StringComparison.Ordinal)),
                "关闭统计后误请求梯度或合成价格.");
        }

        /// <summary>从真实映射的点位和加载记录核对同一决策的价格及梯度.</summary>
        /// <param name="game">本地模拟游戏.</param>
        /// <param name="format">待核对的格式.</param>
        /// <param name="unit">预期实际单元.</param>
        /// <param name="expected">Python 原模型预测的美元 eCPM.</param>
        private static void CheckPrice(ProbeGame game, AdFormat format, string unit, double expected)
        {
            var decision = game.Decision(format);
            var request = game.Rows.Last(row => row.Name == "ls_ad_request" && Equals(row.Data["ad_unit_name"], unit)).Data;
            TestAssert.That(game.Loader.Requests.Last(item => item.Format == format).AdUnitId == unit &&
                Equals(request["decision_id"], decision["decision_id"]) && Equals(decision["selection_reason"], "Model") &&
                Math.Abs((double)decision["reference_ecpm"] - expected) < 1e-8 &&
                Math.Abs((double)request["predicted_value"] - expected) < 1e-8, $"实际价格、档位或决策归属错误, format={format}.");
        }
    }
}
