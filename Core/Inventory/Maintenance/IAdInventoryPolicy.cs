using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Inventory.Maintenance
{
    /// <summary>库存只查询当前需求并反馈状态, 不持有具体路由或决策历史.</summary>
    internal interface IAdInventoryPolicy
    {
        AdTier? Target { get; } // 当前采用的目标档位.
        string DecisionId { get; } // 复核发生时的决策标识.

        /// <summary>确认延迟任务是否仍然有效.</summary>
        /// <param name="tier">实际档位.</param>
        /// <returns>此档位仍需维护时为 true.</returns>
        bool Needs(AdTier tier);

        /// <summary>任务到期后按当前策略重新申请加载.</summary>
        /// <param name="tier">实际档位.</param>
        /// <param name="reason">申请原因.</param>
        /// <param name="parent">仅重试携带的父请求.</param>
        void Request(AdTier tier, AdLoadReason reason, AdLoadContext parent);

        /// <summary>报告已确认的可用性, 不增加真实加载次数.</summary>
        /// <param name="tier">被检查的档位.</param>
        /// <param name="available">可用为 true, 禁用为 false, 等待补货为空.</param>
        /// <param name="source">可用库存的原始加载来源.</param>
        void Report(AdTier tier, bool? available, AdLoadContext source);
    }
}
