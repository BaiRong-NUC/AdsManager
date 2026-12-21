using System;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Platform.Attribution
{
    /// <summary>归因平台适配器只负责把 SDK 配置转换为厂商初始化调用并回传归因信息.</summary>
    public interface IAttributionPlatform
    {
        /// <summary>初始化归因平台并注册归因回调.</summary>
        /// <param name="config">启动时冻结的归因配置快照, 不含业务状态.</param>
        /// <param name="attributionChanged">首次或重复归因变化时由平台转交的厂商无关信息.</param>
        void Initialize(AttributionConfig config, Action<AttributionInfo> attributionChanged);

        /// <summary>把已归属的正收入提交给归因平台.</summary>
        /// <param name="adUnitId">实际展示的广告单元.</param>
        /// <param name="network">平台回调的广告网络.</param>
        /// <param name="placement">本次展示原始版位.</param>
        /// <param name="usd">单次美元金额.</param>
        void TrackRevenue(string adUnitId, string network, string placement, double usd);

        /// <summary>向已初始化的归因平台发送一次业务事件.</summary>
        /// <param name="token">由宿主映射出的事件标识, 不写入日志.</param>
        void TrackEvent(string token);
    }
}
