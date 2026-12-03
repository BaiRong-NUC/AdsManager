using LSFramework.Ads.Configuration;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Routing;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        internal AdUnitRoute RewardedRoute { get; }
        internal AdUnitRoute InterstitialRoute { get; }

        /// <summary>至少启用一种格式时才需要启动广告 SDK.</summary>
        public bool HasEnabledFormats => RewardedRoute != null || InterstitialRoute != null;

        /// <summary>分别配置激励和插屏, 空数组或 null 表示停用该格式.</summary>
        /// <param name="rewardedIds">从基准到最高档排列的单元 ID.</param>
        /// <param name="interstitialIds">从基准到最高档排列的单元 ID.</param>
        public AdFlowConfig(string[] rewardedIds = null, string[] interstitialIds = null)
            : this(rewardedIds, interstitialIds, AdStartupPreloadMode.HighestOnly, AdStartupPreloadMode.HighestOnly)
        {
        }

        /// <summary>显式指定两种格式的单元和各自的启动模式.</summary>
        /// <param name="rewardedIds">激励单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="interstitialIds">插屏单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="rewardedStartupMode">SDK 就绪时的激励预加载模式.</param>
        /// <param name="interstitialStartupMode">SDK 就绪时的插屏预加载模式.</param>
        public AdFlowConfig(
            string[] rewardedIds,
            string[] interstitialIds,
            AdStartupPreloadMode rewardedStartupMode,
            AdStartupPreloadMode interstitialStartupMode)
        {
            // 各格式独立启用, 仅校验有单元的数组.
            if (rewardedIds?.Length > 0)
            {
                RewardedRoute = new AdUnitRoute(AdFormat.REWARDED, rewardedIds, rewardedStartupMode);
            }

            if (interstitialIds?.Length > 0)
            {
                InterstitialRoute = new AdUnitRoute(AdFormat.INTER, interstitialIds, interstitialStartupMode);
            }
        }
    }
}
