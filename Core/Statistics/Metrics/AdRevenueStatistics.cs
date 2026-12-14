using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Statistics.Metrics
{
    /// <summary>同一实际档位和单元的收益历史, 按回调到达顺序维护.</summary>
    [DataContract]
    public sealed class AdRevenueStatistics
    {
        [DataMember] public string AdUnitId { get; internal set; } // 实际展示单元.
        [DataMember] public AdTier Tier { get; internal set; } // 实际展示档位.
        [DataMember] public long Count { get; internal set; } // 包括零收入的有效回调数.
        [DataMember] public double RevenueUsd { get; internal set; } // 累计美元收益.
        [DataMember] public long LastUtcMs { get; internal set; } // 上次收益回调时间.
        [DataMember] public string LastNetwork { get; internal set; } // 最近一次胜出渠道.
        [DataMember] internal List<double> Window = new List<double>(); // 最近十次千次展示收入, 最新在前.
        public IReadOnlyList<double> RecentEcpm => this.Window.AsReadOnly(); // 近期收益序列.
        public double? LastEcpm => this.Window.Count == 0 ? (double?)null : this.Window[0]; // V1 最近值.
        public double? MeanLast3Ecpm => this.Window.Count == 0 ? (double?)null : this.Window.Take(3).Average(); // V1 近期均值.

        /// <summary>追加实际收益并保留模型需要的最长近期窗口.</summary>
        /// <param name="usd">有效美元金额.</param>
        /// <param name="time">收益回调时间.</param>
        /// <param name="network">胜出渠道.</param>
        internal void Add(double usd, long time, string network)
        {
            // 累计值不随窗口淘汰而减少.
            Count++;
            RevenueUsd += usd;
            LastUtcMs = time;
            LastNetwork = network;

            // 同毫秒到达时沿用采集器顺序.
            this.Window.Insert(0, usd * 1000);
            if (this.Window.Count > 10)
                this.Window.RemoveAt(10);
        }

        /// <summary>隔离后续收益对旧快照的影响.</summary>
        /// <returns>包含独立窗口的副本.</returns>
        internal AdRevenueStatistics Copy()
        {
            var copy = (AdRevenueStatistics)MemberwiseClone();
            copy.Window = new List<double>(this.Window);
            return copy;
        }
    }
}
