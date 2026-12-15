using System;
using System.Linq;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Decision.Data
{
    /// <summary>推理时冻结的 19 项输入, 未知数值保留为空.</summary>
    public sealed class AdTierModelInput
    {
        #region 固定数据 (5 项)

        public string Country { get; } // country, 国家名.
        public string DeviceBrand { get; } // device_brand, 设备品牌.
        public string OsVersion { get; } // os_version, 系统主版本.
        public string Language { get; } // language, 系统语言代码.
        public AdFormat Format { get; } // ad_format, 本次请求的广告格式.

        #endregion

        #region 序列信息 (14 项)

        public int? InstallDays { get; } // install_days, 首次触达天数.
        public int? ActiveDays7D { get; } // active_days_7d, 近七天活跃天数.
        public long? SessionSeconds { get; } // session_duration, 游戏会话秒数.
        public long? TodayPlayTime { get; } // play_time_today, 当日已结算游戏秒数.

        public double? LastEcpm { get; } // ecpm_lag_1, 最近一次同格式有效价格.
        public double? SecondEcpm { get; } // ecpm_lag_2, 倒数第二次价格.
        public double? ThirdEcpm { get; } // ecpm_lag_3, 倒数第三次价格.
        public double? MeanLast3Ecpm { get; } // ecpm_mean_3, 最近最多三次均价.
        public double? MeanLast10Ecpm { get; } // ecpm_mean_10, 最近最多十次均价.
        public double? StdLast10Ecpm { get; } // ecpm_std_10, 同一窗口的总体标准差.
        public double? SecondsSinceLast { get; } // seconds_since_last_ad, 距最近展示秒数.
        public long? SessionAdCount { get; } // session_ad_count, 本次运行展示数.
        public long? TodayAdCount { get; } // today_ad_count, 当日展示数.
        public long? HistoryAdCount { get; } // history_ad_count, 历史有效收益笔数.

        #endregion

        /// <summary>从同一轮的宿主输入和同格式统计生成特征.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="sample">推理前的宿主输入.</param>
        /// <param name="statistics">当前格式的本地统计.</param>
        internal AdTierModelInput(AdFormat format, AdTrainingSample sample, AdStatisticsSnapshot statistics)
        {
            Format = format;
            Country = sample.Environment.Country ?? "UNKNOWN";
            DeviceBrand = sample.Environment.DeviceBrand ?? "UNKNOWN";
            OsVersion = sample.Environment.OsVersion?.Split('.')[0] ?? "UNKNOWN";
            Language = sample.Environment.Language ?? "UNKNOWN";
            InstallDays = sample.Environment.InstallDays;
            ActiveDays7D = sample.Player?.ActiveDays7D;
            SessionSeconds = sample.Player?.SessionSeconds;
            TodayPlayTime = sample.Player?.TodayPlayTime;

            // 未启用统计与已启用但没有展示的零计数不同.
            if (statistics == null)
                return;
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
