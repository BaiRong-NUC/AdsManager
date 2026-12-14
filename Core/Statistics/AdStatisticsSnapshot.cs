using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Statistics.Metrics;

namespace LSFramework.Ads.Statistics
{
    /// <summary>单格式统计摘要, 对外只读, 不包含业务事件明细.</summary>
    [DataContract]
    public sealed class AdStatisticsSnapshot
    {
        [DataMember(IsRequired = true)] internal int Version = 1; // 摘要结构版本.
        [DataMember(IsRequired = true)] public AdFormat Format { get; internal set; } // 所属格式.
        [DataMember] public long UtcDay { get; internal set; } // 自 Unix 纪元起的 UTC 天数.
        [DataMember] public AdBehaviorStatistics Today { get; internal set; } = new AdBehaviorStatistics(); // 当日统计.
        [DataMember] public AdBehaviorStatistics Lifetime { get; internal set; } = new AdBehaviorStatistics(); // 持久化累计统计.
        public AdBehaviorStatistics Session { get; internal set; } = new AdBehaviorStatistics(); // 本次运行不落盘.
        public long CapturedUtcMs { get; internal set; } // 本次读取时间, 不从旧文件恢复.
        [DataMember] internal List<AdTierStatistics> TierRows = new List<AdTierStatistics>(); // 实际档位计数.
        [DataMember] internal List<AdRevenueStatistics> RevenueRows = new List<AdRevenueStatistics>(); // 单元收益窗口.
        [DataMember] internal List<AdOpportunityStatistics> OpportunityRows = new List<AdOpportunityStatistics>(); // 目标与版位计数.
        [DataMember] internal List<LoadLink> Loads = new List<LoadLink>(); // 最近加载与库存的关联.
        [DataMember] internal List<ShowLink> Shows = new List<ShowLink>(); // 最近展示与收益的关联.
        public IReadOnlyList<AdTierStatistics> Tiers => this.TierRows.AsReadOnly(); // 各档位表现.
        public IReadOnlyList<AdRevenueStatistics> Revenues => this.RevenueRows.AsReadOnly(); // 各实际单元收益.
        public IReadOnlyList<AdOpportunityStatistics> Opportunities => this.OpportunityRows.AsReadOnly(); // 原目标的机会表现.

        /// <summary>仅匹配当前格式下指定的基准单元.</summary>
        /// <param name="unit">配置中的基准单元 ID.</param>
        /// <returns>V1 可用的历史, 没有样本时为空.</returns>
        public AdRevenueStatistics Baseline(string unit) =>
            this.RevenueRows.Find(row => row.Tier == AdTier.Base && row.AdUnitId == unit);

        /// <summary>恢复前核对格式、版本和必要集合.</summary>
        /// <param name="format">期望的格式.</param>
        /// <returns>是否能安全使用该摘要.</returns>
        internal bool Valid(AdFormat format) => this.Version == 1 && Format == format && Today != null && Lifetime != null &&
            this.TierRows != null && this.TierRows.All(row => row != null) &&
            this.RevenueRows != null && this.RevenueRows.All(row => row?.Window != null && row.Window.Count <= 10) &&
            this.OpportunityRows != null && this.OpportunityRows.All(row => row != null) &&
            this.Loads != null && this.Loads.All(link => link != null) &&
            this.Shows != null && this.Shows.All(link => link != null);

        /// <summary>复制读者所需的统计, 写盘时额外复制回调关联.</summary>
        /// <param name="persist">是否用于持久化.</param>
        /// <returns>不与后续事件共享可变对象的快照.</returns>
        internal AdStatisticsSnapshot Copy(bool persist)
        {
            // 只复制统计所需的汇总数据.
            var copy = new AdStatisticsSnapshot
            {
                Format = Format,
                UtcDay = UtcDay,
                Session = Session.Copy(),
                Today = Today.Copy(),
                Lifetime = Lifetime.Copy(),
                TierRows = this.TierRows.Select(row => row.Copy()).ToList(),
                RevenueRows = this.RevenueRows.Select(row => row.Copy()).ToList(),
                OpportunityRows = this.OpportunityRows.Select(row => row.Copy()).ToList()
            };

            // 关联信息只用于恢复和去重, 不暴露给推理调用方.
            if (persist)
            {
                copy.Loads = this.Loads.Select(link => link.Copy()).ToList();
                copy.Shows = this.Shows.Select(link => link.Copy()).ToList();
            }
            return copy;
        }
    }
}
