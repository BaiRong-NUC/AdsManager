using System;
using System.Collections.Generic;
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

        internal List<(string Unit, string Network, string Placement, double Usd)> Revenues { get; } =
            new List<(string, string, string, double)>(); // 用于核对全屏与 Banner 的正收入和原版位.

        /// <summary>把已归属的正收入提交给归因平台.</summary>
        /// <param name="adUnitId">实际展示的广告单元.</param>
        /// <param name="network">平台回调的广告网络.</param>
        /// <param name="placement">本次展示原始版位.</param>
        /// <param name="usd">单次美元金额.</param>
        public void TrackRevenue(string adUnitId, string network, string placement, double usd)
        {
            this.Revenues.Add((adUnitId, network, placement, usd));
        }
    }
}
