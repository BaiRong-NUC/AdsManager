using LSFramework.Ads.Decision.Features;

namespace LSFramework.Ads.Contracts.Statistics
{
    /// <summary>宿主提供的统计摘要存储.</summary>
    public interface IAdStatisticsStore
    {
        /// <summary>启动时恢复指定格式的摘要.</summary>
        /// <param name="format">广告格式.</param>
        /// <returns>已保存的摘要, 无文件时返回空引用.</returns>
        AdStatisticsSnapshot Load(AdFormat format);

        /// <summary>替换同格式的旧摘要.</summary>
        /// <param name="snapshot">与实时数据隔离的快照.</param>
        void Save(AdStatisticsSnapshot snapshot);
    }
}
