using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tracking;

namespace LSFramework.Ads
{
    /// <summary>游戏在启动时提供的分格式广告配置.</summary>
    public sealed class AdsConfig
    {
        public AdTierModel Model { get; set; } // 启动前注入的价格预测函数, 缺省时只用基准.
        public bool LowerOnLoadFailure { get; set; } = true; // 目标加载失败后逐档回落, 基准继续退避.
        public string[] RewardedIds { get; set; } // 激励单元, 首项是基准.
        public string[] InterstitialIds { get; set; } // 插屏单元, 首项是基准.
        public double[] RewardedBoundaries { get; set; } // 激励梯度之间的美元 eCPM 分界.
        public double[] InterstitialBoundaries { get; set; } // 插屏梯度之间的美元 eCPM 分界.
        public AdTrackingOptions Tracking { get; } = new AdTrackingOptions(); // 初始化时绑定的采集选项.

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元数组, 下标 0 为基准.</param>
        /// <param name="interstitialIds">插屏单元数组, 下标 0 为基准.</param>
        /// <param name="rewardedBoundaries">激励梯度间的美元 eCPM 分界.</param>
        /// <param name="interstitialBoundaries">插屏梯度间的美元 eCPM 分界.</param>
        public AdsConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null)
        {
            RewardedIds = rewardedIds;
            InterstitialIds = interstitialIds;
            RewardedBoundaries = rewardedBoundaries;
            InterstitialBoundaries = interstitialBoundaries;
        }

        /// <summary>初始化时校验单元并冻结本次运行的流程配置.</summary>
        /// <returns>两种格式共享的流程配置.</returns>
        internal AdFlowConfig BuildFlowConfig()
        {
            return new AdFlowConfig(RewardedIds, InterstitialIds, RewardedBoundaries, InterstitialBoundaries)
            {
                LowerOnLoadFailure = LowerOnLoadFailure,
                Samples = Tracking.BindSamples()
            };
        }
    }
}
