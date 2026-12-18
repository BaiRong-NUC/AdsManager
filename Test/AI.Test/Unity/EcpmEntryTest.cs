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
