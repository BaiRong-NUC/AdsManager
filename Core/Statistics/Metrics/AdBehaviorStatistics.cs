using System.Runtime.Serialization;

namespace LSFramework.Ads.Statistics.Metrics
{
    /// <summary>一个时间范围内的玩家广告行为.</summary>
    [DataContract]
    public sealed class AdBehaviorStatistics
    {
        [DataMember] public long Requests { get; internal set; } // 全部业务展示请求.
        [DataMember] public long Displayed { get; internal set; } // 确认展示数.
        [DataMember] public long Rewarded { get; internal set; } // 已确认展示且获得奖励的次数.
        [DataMember] public long Paid { get; internal set; } // 已归属收益笔数.
        [DataMember] public double RevenueUsd { get; internal set; } // 已归属美元收入.
        [DataMember] public long? LastShowUtcMs { get; internal set; } // 最近确认展示时间.

        /// <summary>复制当前时间范围内的计数.</summary>
        /// <returns>独立行为快照.</returns>
        internal AdBehaviorStatistics Copy() => (AdBehaviorStatistics)MemberwiseClone();
    }
}
