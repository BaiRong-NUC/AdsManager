using System;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Inventory.Loading
{
    /// <summary>一次真实加载的终态. 业务保留原始原因, 采集端仅映射错误码和分类.</summary>
    internal readonly struct AdLoadResult
    {
        internal AdLoadContext Source { get; } // 发单来源, 成功时包含就绪时刻.
        internal bool Success => Source.LoadedAt.HasValue; // 即使失败没有描述, 也能区分结果.
        internal TimeSpan Duration { get; } // 从发单到结束的耗时, 不含退避.
        internal string Reason { get; } // 仅供业务诊断的原始说明.
        internal int? ErrorCode { get; } // 平台提供的数值错误码.
        internal bool CanRetry { get; } // 失败后是否允许按策略重试.
        internal bool Threw { get; } // 平台调用是否在返回结果前抛错.
        internal AdPlatformInfo Info { get; } // 该次回调提供的渠道、估值和响应.

        /// <summary>在分发给库存、决策和采集前固定同一份结果.</summary>
        /// <param name="source">实际加载来源.</param>
        /// <param name="endedAt">收到终态时的单调时间.</param>
        /// <param name="reason">失败详情.</param>
        /// <param name="errorCode">平台错误码.</param>
        /// <param name="canRetry">平台是否允许重试.</param>
        /// <param name="threw">是否为同步调用异常.</param>
        /// <param name="info">可选的平台回调数据.</param>
        internal AdLoadResult(AdLoadContext source, TimeSpan endedAt, string reason = null,
            int? errorCode = null, bool canRetry = true, bool threw = false, AdPlatformInfo info = default)
        {
            Source = source;
            Duration = endedAt - source.StartedAt;
            Reason = reason;
            ErrorCode = errorCode;
            CanRetry = !source.LoadedAt.HasValue && canRetry;
            Threw = threw;
            Info = info;
        }
    }
}
