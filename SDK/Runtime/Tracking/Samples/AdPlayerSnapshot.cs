namespace LSFramework.Ads.Tracking.Samples
{
    /// <summary>游戏在采样时已知的行为统计, 未授权或未知的值留空.</summary>
    public struct AdPlayerSnapshot
    {
        public int? CurrentLevel { get; set; } // 当前关卡序号.
        public long? TotalPlayTime { get; set; } // 累计有效游戏秒数.
        public long? TodayPlayTime { get; set; } // 游戏当日有效游戏秒数.
        public int? ActiveDays { get; set; } // 累计活跃天数.
        public int? ActiveDays7D { get; set; } // 含今日的近七天活跃天数.
        public long? SessionSeconds { get; set; } // 宿主当前会话经过秒数.
        public bool? IsPayer { get; set; } // 是否曾付费.
        public double? TotalPurchaseUsd { get; set; } // 累计付费美元金额.
        public int? PurchaseCount { get; set; } // 累计付费次数.
        public int? DaysSinceLastPurchase { get; set; } // 距上次付费天数, 未付费时为空.
        public int? SessionCount { get; set; } // 累计游戏启动次数.
        public string AcquisitionChannel { get; set; } // 获客渠道分类, 不填用户标识.

        /// <summary>过滤非法计数和非有限金额, 保留真实零值.</summary>
        /// <returns>供本地与远程共用的快照副本.</returns>
        internal AdPlayerSnapshot Normalize()
        {
            // 独立校验每个字段, 单个缺失值不影响其他统计.
            return new AdPlayerSnapshot
            {
                CurrentLevel = CurrentLevel >= 0 ? CurrentLevel : null,
                TotalPlayTime = TotalPlayTime >= 0 ? TotalPlayTime : null,
                TodayPlayTime = TodayPlayTime >= 0 ? TodayPlayTime : null,
                ActiveDays = ActiveDays >= 0 ? ActiveDays : null,
                ActiveDays7D = ActiveDays7D >= 0 && ActiveDays7D <= 7 ? ActiveDays7D : null,
                SessionSeconds = SessionSeconds >= 0 ? SessionSeconds : null,
                SessionCount = SessionCount >= 0 ? SessionCount : null,
                AcquisitionChannel = !string.IsNullOrWhiteSpace(AcquisitionChannel) && AcquisitionChannel.Length <= 100
                    ? AcquisitionChannel : null,

                // 未付费时不存在上次付费日期, 不能把缺失天数当作今日付费.
                IsPayer = IsPayer,
                PurchaseCount = PurchaseCount >= 0 ? PurchaseCount : null,
                TotalPurchaseUsd = TotalPurchaseUsd >= 0 && TotalPurchaseUsd <= double.MaxValue ? TotalPurchaseUsd : null,
                DaysSinceLastPurchase = IsPayer != false && DaysSinceLastPurchase >= 0 ? DaysSinceLastPurchase : null
            };
        }
    }
}
