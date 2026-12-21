using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace LSFramework.Ads.Decision.Data
{
    /// <summary>本轮模型只读取已冻结的统计标量, 无法接触可变的频控、存储和事件接收器.</summary>
    internal interface IAdModelHistory
    {
        bool LatestPending { get; } // 最近一次确认展示是否仍待结算.
        long SessionDisplayed { get; } // 本次运行已展示数.
        long TodayDisplayed { get; } // 当前 UTC 日已展示数.
        long Paid { get; } // 已归属的实收数.
        long CapturedUtcMs { get; } // 决策开始时的历史观察时刻.
        long? LastShowUtcMs { get; } // 上次确认展示时刻.
        IReadOnlyList<KeyValuePair<long, double>> Prices { get; } // 按展示倒序排列的最近实收价格.
    }

    /// <summary>推理时冻结的 19 项输入, 未知数值保留为空.</summary>
    [DataContract]
    public sealed class AdTierModelInput
    {
        #region 固定数据 (5 项)

        [DataMember] public string Country { get; private set; } // country, 大写国家或地区代码, 未知为 UNKNOWN.
        [DataMember] public string DeviceBrand { get; private set; } // device_brand, 设备品牌.
        [DataMember] public string OsVersion { get; private set; } // os_version, 系统主版本.
        [DataMember] public string Language { get; private set; } // language, 系统语言代码.
        [DataMember] public AdFormat Format { get; private set; } // ad_format, 本次请求的广告格式.

        #endregion

        #region 序列信息 (14 项)

        [DataMember] public int? InstallDays { get; private set; } // install_days, 首次触达天数.
        [DataMember] public int? ActiveDays7D { get; private set; } // active_days_7d, 近七天活跃天数.
        [DataMember] public long? SessionSeconds { get; private set; } // session_duration, 游戏会话秒数.
        [DataMember] public long? TodayPlayTime { get; private set; } // play_time_today, 当日已结算游戏秒数.

        [DataMember] public double? LastEcpm { get; private set; } // ecpm_lag_1, 最近一次同格式有效价格.
        [DataMember] public double? SecondEcpm { get; private set; } // ecpm_lag_2, 倒数第二次价格.
        [DataMember] public double? ThirdEcpm { get; private set; } // ecpm_lag_3, 倒数第三次价格.
        [DataMember] public double? MeanLast3Ecpm { get; private set; } // ecpm_mean_3, 最近最多三次均价.
        [DataMember] public double? MeanLast10Ecpm { get; private set; } // ecpm_mean_10, 最近最多十次均价.
        [DataMember] public double? StdLast10Ecpm { get; private set; } // ecpm_std_10, 同一窗口的总体标准差.
        [DataMember] public double? SecondsSinceLast { get; private set; } // seconds_since_last_ad, 距最近展示秒数.
        [DataMember] public long? SessionAdCount { get; private set; } // session_ad_count, 本次运行展示数.
        [DataMember] public long? TodayAdCount { get; private set; } // today_ad_count, 当日展示数.
        [DataMember] public long? HistoryAdCount { get; private set; } // history_ad_count, 历史有效收益笔数.

        #endregion

        // 仅用于本轮结算保护, 与快照 recent_shows 的第一项同源, 不作为额外模型特征或存档字段.
        internal bool LatestPending { get; }

        /// <summary>从同一轮的宿主输入和同格式统计生成特征.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="context">推理前的宿主输入.</param>
        /// <param name="statistics">当前格式的本地统计.</param>
        internal AdTierModelInput(AdFormat format, AdModelContext context, IAdModelHistory statistics)
        {
            Format = format;
            Country = context.Country ?? "UNKNOWN";
            DeviceBrand = context.DeviceBrand ?? "UNKNOWN";
            OsVersion = context.OsVersion?.Split('.')[0] ?? "UNKNOWN";
            Language = context.Language ?? "UNKNOWN";
            InstallDays = context.InstallDays;
            ActiveDays7D = context.ActiveDays7D;
            SessionSeconds = context.SessionSeconds;
            TodayPlayTime = context.TodayPlayTime;

            // 未启用统计与已启用但没有展示的零计数不同.
            if (statistics == null)
                return;
            LatestPending = statistics.LatestPending;
            SessionAdCount = statistics.SessionDisplayed;
            TodayAdCount = statistics.TodayDisplayed;
            HistoryAdCount = statistics.Paid;
            var elapsed = statistics.CapturedUtcMs - statistics.LastShowUtcMs;
            if (elapsed >= 0)
                SecondsSinceLast = elapsed / 1000d;

            // 同格式合并各单元, 不足十笔时使用实际样本数.
            var prices = statistics.Prices;
            if (prices == null || prices.Count == 0)
                return;
            LastEcpm = prices[0].Value;
            if (prices.Count >= 2)
                SecondEcpm = prices[1].Value;
            if (prices.Count >= 3)
                ThirdEcpm = prices[2].Value;
            MeanLast3Ecpm = prices.Take(3).Average(entry => entry.Value);
            var mean = prices.Average(entry => entry.Value);
            MeanLast10Ecpm = mean;
            StdLast10Ecpm = Math.Sqrt(prices.Average(entry => Math.Pow(entry.Value - mean, 2)));
        }
    }
}
