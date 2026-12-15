using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        public bool LowerOnLoadFailure { get; set; } // 启动前开启后, 目标加载失败逐档退至基准.
        public AdSampleSource Samples { get; set; } // 推理和训练样本共用的宿主输入.
        public IAdStatisticsReader Statistics { get; set; } // 选档前读取的本地统计, 可独立于远程上报启用.
        internal AdUnitConfig Rewarded { get; } // 激励的单元与分界配置.
        internal AdUnitConfig Interstitial { get; } // 插屏的单元与分界配置.

        /// <summary>至少启用一种格式时才需要启动广告 SDK.</summary>
        public bool HasEnabledFormats => Rewarded != null || Interstitial != null;

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="interstitialIds">插屏单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="rewardedBoundaries">激励价格分界, 基准不参与.</param>
        /// <param name="interstitialBoundaries">插屏价格分界, 基准不参与.</param>
        public AdFlowConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null)
        {
            // 各格式独立启用, 仅校验有单元的数组.
            if (rewardedIds?.Length > 0)
            {
                Rewarded = new AdUnitConfig(AdFormat.REWARDED, rewardedIds, rewardedBoundaries);
            }

            if (interstitialIds?.Length > 0)
            {
                Interstitial = new AdUnitConfig(AdFormat.INTER, interstitialIds, interstitialBoundaries);
            }
        }
    }
}
