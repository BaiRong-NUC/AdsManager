using System.Runtime.Serialization;

namespace LSFramework.Ads.Decision.Data
{
    /// <summary>展示所对应的动作, 由展示时的选择和库存原始来源共同确定.</summary>
    public enum AdShowSource
    {
        Unknown = 0, // 缺少来源的历史记录.
        Base = 1, // 普通基准展示, 包括常规轮的基准兜底.
        Normal = 2, // 常规梯度展示.
        Probe = 3, // 本轮上探的高档展示.
        ProbeFallback = 4, // 上探轮使用基准兜底.
        ReusedProbe = 5, // 其他轮次复用先前上探加载的梯度库存.
        ProbeNormal = 6 // 本轮上探高档失败后展示原常规档, 不计入普通展示.
    }

    /// <summary>一次确认展示在读取历史时的结算快照, 迟到收益只能更新后续快照.</summary>
    [DataContract]
    public struct AdShowRecord
    {
        [DataMember] public string ShowId { get; internal set; } // 原展示机会标识.
        [DataMember] public long Order { get; internal set; } // 同格式跨会话累计展示序号.
        [DataMember] public long DisplayedUtcMs { get; internal set; } // 收到展示确认的 UTC 毫秒时间.
        [DataMember] public AdShowSource Source { get; internal set; } // 展示动作, 独立于广告单元价格.
        [DataMember] public double? RevenueUsd { get; internal set; } // 单次实际收益, 待结算为空, 真实零保留.
        [DataMember] public long? RevenueUtcMs { get; internal set; } // 收益实际到达时间, 可能早于展示确认.
        public bool IsSettled => RevenueUsd.HasValue; // 收到有效收益即结算.
        public double? Ecpm => RevenueUsd * 1000; // 同一笔收入对应的美元千次展示价格.
    }
}
