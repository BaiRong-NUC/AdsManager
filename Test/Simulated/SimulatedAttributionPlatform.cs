using System;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Test.Simulated
{
    /// <summary>离线模拟 Adjust 初始化与归因回调, 不访问真实 Adjust 服务.</summary>
    internal sealed class SimulatedAttributionPlatform : IAttributionPlatform
    {
        private Action<AttributionInfo> _callback; // 初始化时由 SDK 注册的归因入口.

        /// <summary>累计初始化调用次数.</summary>
        internal int InitializeCalls { get; private set; }

        /// <summary>是否模拟初始化抛错.</summary>
        internal bool ThrowOnInitialize { get; set; }

        /// <summary>初始化时保存的配置快照.</summary>
        internal AttributionConfig ReceivedConfig { get; private set; }

        /// <summary>记录初始化调用并保存归因回调.</summary>
        /// <param name="config">SDK 冻结的归因配置.</param>
        /// <param name="attributionChanged">SDK 的归因回调入口.</param>
        public void Initialize(AttributionConfig config, Action<AttributionInfo> attributionChanged)
        {
            this.InitializeCalls++;
            if (this.ThrowOnInitialize)
                throw new InvalidOperationException("模拟 Adjust 初始化失败.");

            this.ReceivedConfig = config;
            this._callback = attributionChanged;
        }

        /// <summary>由测试模拟平台投递一次归因回调.</summary>
        /// <param name="attribution">归因信息.</param>
        internal void EmitAttribution(AttributionInfo attribution)
        {
            this._callback?.Invoke(attribution);
        }
    }
}
