using System;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Platform.Contracts;
#if !UNITY_5_3_OR_NEWER
using LSFramework.Ads.Test.Simulated;
#endif

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>提取 MAX Bidding 回调允许采集的字段, 不携带凭据或平台对象.</summary>
    internal static class MaxAdDetails
    {
        /// <summary>按平台顺序复制响应, 读取失败时仍允许核心结算本次请求.</summary>
        /// <param name="info">加载成功或展示失败时的广告信息.</param>
        /// <param name="waterfall">MAX 的响应容器, 展示阶段不读取.</param>
        /// <returns>可安全交给核心的广告信息.</returns>
        internal static AdPlatformInfo Read(MaxSdkBase.AdInfo info, MaxSdkBase.WaterfallInfo waterfall)
        {
            var result = new AdPlatformInfo();
            try
            {
                // MAX 缺失收益时可能返回 -1, 不将其修正为零.
                if (info != null)
                {
                    result.Network = info.NetworkName;
                    result.CreativeIdentifier = info.CreativeIdentifier;
                    result.Precision = info.RevenuePrecision;
                    if (info.Revenue >= 0 && info.Revenue <= double.MaxValue)
                        result.ValueUsd = info.Revenue;
                }

                // MAX 在响应缺失时也会构造空列表, 此时保留未知状态.
                var responses = waterfall?.NetworkResponses;
                if (responses == null || responses.Count == 0)
                    return result;
                var records = new AdNetworkResponse[responses.Count];
                for (var index = 0; index < responses.Count; index++)
                {
                    var response = responses[index];
                    if (response == null)
                        continue;
                    records[index] = new AdNetworkResponse
                    {
                        Network = response.MediatedNetwork?.Name,
                        State = response.AdLoadState switch
                        {
                            MaxSdkBase.MaxAdLoadState.AdLoadNotAttempted => AdResponseState.NotAttempted,
                            MaxSdkBase.MaxAdLoadState.AdLoaded => AdResponseState.Loaded,
                            MaxSdkBase.MaxAdLoadState.FailedToLoad => AdResponseState.Failed,
                            _ => AdResponseState.Unknown
                        },
                        LatencyMs = response.LatencyMillis,
                        ErrorCode = (int?)response.Error?.Code
                    };
                }
                result.Responses = records;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取 MAX 渠道响应失败, 保留广告回调. {exception}");
            }
            return result;
        }
    }
}
