using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Statistics.Metrics
{
    /// <summary>按实际档位统计平台表现, 比率无分母时返回空值.</summary>
    [DataContract]
    public sealed class AdTierStatistics
    {
        [DataMember] public AdTier Tier { get; internal set; } // 实际档位.
        [DataMember] public long Requests { get; internal set; } // 实际发单次数.
        [DataMember] public long Retries { get; internal set; } // 其中实际重试次数.
        [DataMember] public long Loaded { get; internal set; } // 成功库存数.
        [DataMember] public long Failed { get; internal set; } // 加载失败数.
        [DataMember] public long ConsecutiveLoadFailures { get; internal set; } // 连续加载失败数.
        [DataMember] public long SuccessMs { get; internal set; } // 有效成功耗时总和.
        [DataMember] public long SuccessTimed { get; internal set; } // 有耗时的成功次数.
        [DataMember] public long FailureMs { get; internal set; } // 有效失败耗时总和.
        [DataMember] public long FailureTimed { get; internal set; } // 有耗时的失败次数.
        [DataMember] public long Expired { get; internal set; } // 已确认过期的库存.
        [DataMember] public long Used { get; internal set; } // 成功展示且能关联加载的库存.
        [DataMember] public long Submitted { get; internal set; } // 已提交平台的展示数.
        [DataMember] public long Displayed { get; internal set; } // 平台确认展示数.
        [DataMember] public long DisplayFailures { get; internal set; } // 确认展示前的失败数.
        [DataMember] public long ConsecutiveDisplayFailures { get; internal set; } // 连续展示失败数.
        [DataMember] public long PaidDisplays { get; internal set; } // 已获收益的确认展示数.
        [DataMember] public double RevenueUsd { get; internal set; } // 确认展示的美元收益.
        public double? LoadSuccessRate => Ratio(Loaded, Loaded + Failed); // 排除在途请求.
        public double? AverageLoadMs => Ratio(SuccessMs + FailureMs, SuccessTimed + FailureTimed); // 排除退避时间.
        public double? ExpirationRate => Ratio(Expired, Loaded); // 过期率.
        public double? Utilization => Ratio(Used, Loaded); // 库存利用率.
        public double? DisplaySuccessRate => Ratio(Displayed, Submitted); // 实际展示成功率.
        public double? RevenueCoverage => Ratio(PaidDisplays, Displayed); // 收益回调覆盖率.
        public double? Ecpm => PaidDisplays == 0 ? null : Ratio(RevenueUsd * 1000, Displayed); // 按全部确认展示计算.

        /// <summary>统一处理没有样本的比率.</summary>
        /// <param name="total">累计指标.</param>
        /// <param name="count">样本数.</param>
        /// <returns>有样本时的比率.</returns>
        internal static double? Ratio(double total, long count) => count == 0 ? (double?)null : total / count;

        /// <summary>结算一次加载, 耗时缺失时只更新结果计数.</summary>
        /// <param name="success">加载是否成功.</param>
        /// <param name="duration">从发单到终态的毫秒数.</param>
        internal void Complete(bool success, long? duration)
        {
            // 只有真实终态改变连续失败次数.
            if (success)
            {
                Loaded++;
                ConsecutiveLoadFailures = 0;
            }
            else
            {
                Failed++;
                ConsecutiveLoadFailures++;
            }

            // 成功和失败分别维护耗时分母.
            if (!(duration >= 0))
                return;
            if (success)
            {
                SuccessMs += duration.Value;
                SuccessTimed++;
            }
            else
            {
                FailureMs += duration.Value;
                FailureTimed++;
            }
        }

        /// <summary>复制当前档位计数.</summary>
        /// <returns>脱离实时统计的副本.</returns>
        internal AdTierStatistics Copy() => (AdTierStatistics)MemberwiseClone();
    }
}
