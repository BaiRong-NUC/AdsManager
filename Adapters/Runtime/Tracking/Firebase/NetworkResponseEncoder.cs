using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LSFramework.Ads.Contracts.Loading;

namespace LSFramework.Ads.Adapters.Runtime.Tracking.Firebase
{
    /// <summary>将渠道响应按协议 v1 写入同一次加载事件.</summary>
    internal static class NetworkResponseEncoder
    {
        private const int MaxLength = 100; // 每个字符串参数允许的最大字符数.
        private const int MaxParts = 8; // 数据组约定的最大片数.
        private const int MetadataCount = 3; // 版本、原始条数和截断标记.

        /// <summary>保留可容纳的完整记录前缀, 不跨片拆开记录.</summary>
        /// <param name="row">已经写入固定参数的加载结果.</param>
        /// <param name="responses">有序的渠道响应, 空引用表示平台未提供.</param>
        internal static void Append(Dictionary<string, object> row, AdNetworkResponse[] responses)
        {
            if (responses == null || row.Count + MetadataCount > 25)
                return;

            // 给元数据留足参数, 先写满当前片再处理下一条.
            var limit = Math.Min(MaxParts, 25 - row.Count - MetadataCount);
            var buffer = new StringBuilder(MaxLength);
            var index = 0;
            for (var part = 1; part <= limit && index < responses.Length; part++)
            {
                buffer.Clear();
                while (index < responses.Length)
                {
                    var record = Encode(responses[index]);
                    if (buffer.Length + (buffer.Length == 0 ? 0 : 1) + record.Length > MaxLength)
                        break;
                    if (buffer.Length > 0)
                        buffer.Append('|');
                    buffer.Append(record);
                    index++;
                }
                if (buffer.Length == 0)
                    break;
                var key = part == 1 ? "network_responses" : "network_responses_" + part.ToString(CultureInfo.InvariantCulture);
                row[key] = buffer.ToString();
            }

            // 已确认的空数组同样需要保留版本和零计数.
            row["network_response_version"] = 1L;
            row["network_response_count"] = (long)responses.Length;
            row["network_response_truncated"] = index < responses.Length ? 1L : 0L;
        }

        /// <summary>按语义编码状态, 只为已尝试的渠道写入有效耗时.</summary>
        /// <param name="response">一条渠道响应.</param>
        /// <returns>固定四列的 ASCII 记录.</returns>
        private static string Encode(AdNetworkResponse response)
        {
            var state = response.State switch
            {
                AdResponseState.NotAttempted => 0,
                AdResponseState.Loaded => 1,
                AdResponseState.Failed => 2,
                _ => 9
            };
            var latency = (state == 1 || state == 2) && response.LatencyMs >= 0 ? response.LatencyMs : null;
            var code = state == 2 ? response.ErrorCode : null;
            return FormattableString.Invariant($"{NetworkCode(response.Network)}:{state}:{latency}:{code}");
        }

        /// <summary>归并已知的 MAX 渠道名称, 未登记的渠道不猜测.</summary>
        /// <param name="name">MAX 提供的渠道名称.</param>
        /// <returns>协议 v1 的两位渠道码.</returns>
        private static string NetworkCode(string name)
        {
            var key = name?.Trim().ToLowerInvariant();
            const string suffix = " bidding";
            if (key != null && key.EndsWith(suffix, StringComparison.Ordinal))
                key = key.Substring(0, key.Length - suffix.Length);
            switch (key)
            {
                case "applovin": return "01";
                case "google":
                case "google admob":
                case "admob": return "02";
                case "facebook":
                case "meta":
                case "meta audience network": return "03";
                case "unity ads":
                case "unityads": return "04";
                case "mintegral": return "05";
                case "pangle": return "06";
                case "ironsource": return "07";
                case "liftoff monetize":
                case "vungle": return "08";
                case "dt exchange":
                case "fyber": return "09";
                default: return "00";
            }
        }
    }
}
