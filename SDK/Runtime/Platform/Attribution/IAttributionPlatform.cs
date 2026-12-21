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
    }
}
