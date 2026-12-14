using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Statistics.Metrics
{
    /// <summary>按原目标和版位评估业务机会, 兜底收入仍归原目标.</summary>
    [DataContract]
    public sealed class AdOpportunityStatistics
    {
        [DataMember] public AdTier? TargetTier { get; internal set; } // 请求时目标, 空值表示未知.
        [DataMember] public string Placement { get; internal set; } // 原始业务版位.
        [DataMember] public long Requests { get; internal set; } // 包括未提交的业务机会.
        [DataMember] public long Rejected { get; internal set; } // 提交前被拦截的次数.
        [DataMember] public long Failed { get; internal set; } // 提交后未能展示的次数.
        [DataMember] public long Displayed { get; internal set; } // 成功展示数.
        [DataMember] public long Fallbacks { get; internal set; } // 确认使用基准兜底的次数.
        [DataMember] public long PaidDisplays { get; internal set; } // 收到收益的成功展示数.
        [DataMember] public double RevenueUsd { get; internal set; } // 已确认的机会收益.
        [DataMember] public double FallbackUsd { get; internal set; } // 其中来自兜底的收益.
        public long PendingRevenue => Displayed - PaidDisplays; // 尚未收到收益的展示.
        public double? FillRate => AdTierStatistics.Ratio(Displayed, Requests); // 请求满足率.
        public double? FallbackRate => TargetTier.HasValue ? AdTierStatistics.Ratio(Fallbacks, Displayed) : null; // 未知目标单列.
        public double? RevenuePerOpportunity => Rejected + Failed + PaidDisplays == Requests
            ? AdTierStatistics.Ratio(RevenueUsd, Requests) : null; // 结算后每次机会收益.

        /// <summary>复制一个目标和版位的统计.</summary>
        /// <returns>独立机会快照.</returns>
        internal AdOpportunityStatistics Copy() => (AdOpportunityStatistics)MemberwiseClone();
    }
}
