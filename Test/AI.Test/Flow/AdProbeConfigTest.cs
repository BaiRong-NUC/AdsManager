using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdProbeConfigTest
    {
        /// <summary>检查首测单元表、九个边界等值映射和两种格式的独立开关.</summary>
        internal static void UsInterstitial()
        {
            // 通用 SDK 默认由游戏选择格式. 应用首测配置后, 激励的 ID 和授权仍然独立.
            var config = new AdsConfig(rewardedIds: ["reward"]);
            TestAssert.That(!config.InterstitialProbe.Enabled && !config.RewardedProbe.Enabled, "默认配置不应自动开启实验.");
            config.ApplyAndroidInterstitial();
            var ids = config.InterstitialIds;
            var bands = config.InterstitialBoundaries;
            var units = new AdUnitConfig(AdFormat.INTER, ids, bands, config.InterstitialProbe);
            TestAssert.That(units.CanProbe("United States") && !units.CanProbe("CA") && !units.CanProbe(null)
                && !config.RewardedProbe.Enabled && config.RewardedIds.Single() == "reward", "首测范围或激励配置错误.");
            TestAssert.That(ids.SequenceEqual(["f5633c43d560e0a1", "8af4fad53a5d63fe", "7d4c0e226ab22057", "e7ef9ee357d83f95",
                "5e2bfe75130b1475", "303df191f34a2553", "c21489db7f392951", "660c1cc8d2d9a645", "0248c23b8ca058a0",
                "10b2abd16297830a", "bf13322aad42e7a4"]), "首测单元 ID 或档位顺序不符.");

            // 将实际映射交给模拟加载器, 逐个比较分界左侧和等值时产生的请求.
            TestAssert.That(bands.SequenceEqual([6.856, 10.1298, 13.1969, 16.8942, 22.8908, 30.8466, 43.9469, 72.206, 125.323]),
                "首测价格分界与原表不符.");
            VerifyRequest(config, 7, "7d4c0e226ab22057");
            for (var index = 0; index < bands.Length; index++)
            {
                VerifyRequest(config, Math.BitDecrement(bands[index]), ids[index + 1]);
                VerifyRequest(config, bands[index], ids[index + 2]);
            }
        }

        /// <summary>仅通过备货入口检查插屏请求及实际单元.</summary>
        /// <param name="config">游戏首测配置.</param>
        /// <param name="price">模拟模型返回的价格.</param>
        /// <param name="expected">对应的真实档位 ID, 只交给本地模拟平台.</param>
        private static void VerifyRequest(AdsConfig config, double price, string expected)
        {
            var loader = new RecordingAdLoader();
            var settings = new AdFlowConfig(interstitialIds: config.InterstitialIds,
                interstitialBoundaries: config.InterstitialBoundaries, interstitialProbe: config.InterstitialProbe);
            using var flow = new AdFlow(settings, loader, new RecordingAdPresenter(), (_, _) => true,
                _ => Task.FromResult<double?>(price));

            // 首轮只需要基准和预测命中的一个梯度, 不应把整张单元表逐个发出.
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.SequenceEqual([(AdFormat.INTER, "f5633c43d560e0a1"), (AdFormat.INTER, expected)]),
                $"美国插屏查表错误, ecpm={price}, expected={expected}.");
        }

        /// <summary>验证无效梯度、缺少底价确认和动态停用均走常规路径.</summary>
        internal static void Eligibility()
        {
            // 只有一个梯度或分界无效时, 即使开启开关也无法向上跨档.
            var options = new AdProbeConfig { Enabled = true, ConfirmAscendingFloors = _ => true };
            var ids = new[] { "base", "low", "high" };
            TestAssert.That(!new AdUnitConfig(AdFormat.REWARDED, ["base", "single"], probe: options).CanProbe("US")
                && !new AdUnitConfig(AdFormat.REWARDED, ids, [double.NaN], options).CanProbe("US")
                && !new AdUnitConfig(AdFormat.REWARDED, ids, null, options).CanProbe("US"), "无有效梯度仍允许上探.");

            // 激励可独立选择自己的地区. 单元配置复制后, 外部数组变化不能覆盖已冻结的映射.
            var units = new AdUnitConfig(AdFormat.REWARDED, ids, [5], options);
            ids[2] = "other";
            TestAssert.That(units.CanProbe("jp") && units.AdUnitIds[2] == "high", "激励错误依赖美国插屏表.");
            options.Enabled = false;
            TestAssert.That(!units.CanProbe("US"), "关闭开关后仍允许上探.");
            options.Enabled = true;
            options.ConfirmAscendingFloors = null;
            TestAssert.That(!units.CanProbe("US"), "缺少有效底价顺序确认时仍允许上探.");
            options.ConfirmAscendingFloors = _ => throw new InvalidOperationException("模拟确认失败.");
            TestAssert.That(!units.CanProbe("US"), "授权回调异常影响选档.");
        }
    }
}
