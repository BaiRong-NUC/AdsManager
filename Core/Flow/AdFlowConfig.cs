using LSFramework.Ads.Contracts;
using LSFramework.Ads.Routing;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        internal AdUnitRoute RewardedRoute { get; }

        /// <summary>创建激励配置, 在启动加载前检查两个单元 ID.</summary>
        /// <param name="rewardedTargetId">激励广告优先请求的单元 ID.</param>
        /// <param name="rewardedFallbackId">目标加载失败后请求的兜底单元 ID.</param>
        public AdFlowConfig(string rewardedTargetId, string rewardedFallbackId)
        {
            // 两个 ID 的有效性由路由配置统一校验, 各宿主共用同一规则.
            RewardedRoute = new AdUnitRoute(AdFormat.REWARDED, rewardedTargetId, rewardedFallbackId);
        }
    }
}
