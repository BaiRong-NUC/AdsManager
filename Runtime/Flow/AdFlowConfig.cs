using LSFramework.Ads.Decision.Configuration;
using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Decision.Features;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        public bool LowerOnLoadFailure { get; set; } = true; // 常规首档失败只退一档, 关闭时最多同档重试一次.
        public Func<AdModelContext> ModelContext { get; set; } // 推理前读取的宿主输入.
        public AdTrackingOptions Diagnostics { get; set; } // 决策快照使用的版本与底价.
        public IAdStatisticsReader Statistics { get; set; } // 选档前读取的本地统计, 可独立于远程上报启用.
        internal AdUnitConfig Rewarded { get; } // 激励的单元与分界配置.
        internal AdUnitConfig Interstitial { get; } // 插屏的单元与分界配置.
        internal string LocalModelVersion { get; set; } // 初始化时从内置模型读取的版本, 宿主自定义模型留空.

        /// <summary>至少启用一种格式时才需要启动广告 SDK.</summary>
        public bool HasEnabledFormats => Rewarded != null || Interstitial != null;

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="interstitialIds">插屏单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="rewardedBoundaries">激励价格分界, 基准不参与.</param>
        /// <param name="interstitialBoundaries">插屏价格分界, 基准不参与.</param>
        /// <param name="rewardedProbe">激励的独立上探配置, 省略时关闭.</param>
        /// <param name="interstitialProbe">插屏的独立上探配置, 省略时关闭.</param>
        public AdFlowConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null,
            AdProbeConfig rewardedProbe = null, AdProbeConfig interstitialProbe = null)
        {
            // 各格式独立启用, 仅校验有单元的数组.
            if (rewardedIds?.Length > 0)
            {
                Rewarded = new AdUnitConfig(AdFormat.REWARDED, rewardedIds, rewardedBoundaries, rewardedProbe);
            }

            if (interstitialIds?.Length > 0)
            {
                Interstitial = new AdUnitConfig(AdFormat.INTER, interstitialIds, interstitialBoundaries, interstitialProbe);
            }
        }
    }
}
