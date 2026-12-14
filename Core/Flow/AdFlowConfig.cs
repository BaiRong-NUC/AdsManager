using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        public AdSampleSource Samples { get; set; } // 训练样本所需的宿主输入, 不改变选档规则.
        public IAdStatisticsReader Statistics { get; set; } // 选档前读取的本地统计, 可独立于远程上报启用.
        internal AdUnitRoute RewardedRoute { get; }
        internal AdUnitRoute InterstitialRoute { get; }

        /// <summary>至少启用一种格式时才需要启动广告 SDK.</summary>
        public bool HasEnabledFormats => RewardedRoute != null || InterstitialRoute != null;

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="interstitialIds">插屏单元, 下标 0 为基准. 空数组或 null 停用.</param>
        public AdFlowConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null)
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
