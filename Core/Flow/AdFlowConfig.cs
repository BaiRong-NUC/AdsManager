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
        {
            // 各格式独立启用, 仅校验有单元的数组.
            if (rewardedIds?.Length > 0)
            {
                RewardedRoute = new AdUnitRoute(AdFormat.REWARDED, rewardedIds);
            }

            if (interstitialIds?.Length > 0)
            {
                InterstitialRoute = new AdUnitRoute(AdFormat.INTER, interstitialIds);
            }
        }
    }
}
