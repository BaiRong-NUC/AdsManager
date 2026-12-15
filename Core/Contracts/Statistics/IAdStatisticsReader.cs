using LSFramework.Ads.Decision.Features;

namespace LSFramework.Ads.Contracts.Statistics
{
    /// <summary>决策层只读取调用时已有的统计.</summary>
    public interface IAdStatisticsReader
    {
        /// <summary>读取独立快照, 不触发文件读取.</summary>
        /// <param name="format">广告格式.</param>
        /// <returns>指定格式的统计, 无历史时返回空计数.</returns>
        AdStatisticsSnapshot Read(AdFormat format);
    }
}
