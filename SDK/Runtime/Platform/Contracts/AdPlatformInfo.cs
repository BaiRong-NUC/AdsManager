namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>平台回调提供的广告信息, 用于库存估值比较、诊断和采集.</summary>
    public struct AdPlatformInfo
    {
        internal string CreativeIdentifier { get; set; } // 加载后仅用于本地匹配, 不放入广告事件和存档.
        public string Network { get; set; } // 成功加载或展示失败时的实际渠道.
        public double? ValueUsd { get; set; } // 单次美元估值, 缺失时为空.
        internal double? ValidValueUsd => ValueUsd >= 0 && ValueUsd <= double.MaxValue ? ValueUsd : null; // 库存和点位共用有效估值口径.
        public string Precision { get; set; } // 平台给出的估值精度.
        public AdNetworkResponse[] Responses { get; set; } // 按回调顺序保存, 未知为 null.
    }

    /// <summary>单条渠道响应, 不包含渠道凭据和原始错误对象.</summary>
    public struct AdNetworkResponse
    {
        public string Network { get; set; } // 平台渠道名称.
        public AdResponseState State { get; set; } // 渠道加载状态.
        public long? LatencyMs { get; set; } // 耗时毫秒, 未提供时为空.
        public int? ErrorCode { get; set; } // 此渠道自己的错误码.
    }

    /// <summary>按语义转换的渠道状态, 默认值为未知.</summary>
    public enum AdResponseState
    {
        Unknown,
        NotAttempted,
        Loaded,
        Failed
    }
}
