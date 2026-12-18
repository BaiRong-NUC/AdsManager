namespace LSFramework.Ads.Decision.Data
{
    /// <summary>游戏在预测开始时提供的输入, 未知数值留空.</summary>
    public struct AdModelContext
    {
        #region 固定数据 (广告格式由流程提供)

        public string Country { get; set; } // 宿主输入的地区名称或代码, 推理前统一为大写二字码.
        public string DeviceBrand { get; set; } // 设备品牌.
        public string OsVersion { get; set; } // 操作系统版本.
        public string Language { get; set; } // 系统语言代码.

        #endregion

        #region 序列信息 (广告历史由本地统计提供)

        public int? InstallDays { get; set; } // 安装天数.
        public int? ActiveDays7D { get; set; } // 含今日的近七天活跃天数.
        public long? SessionSeconds { get; set; } // 本次游戏会话秒数.
        public long? TodayPlayTime { get; set; } // 今日已结算游戏秒数.

        #endregion

        /// <summary>按字段过滤异常值, 保留真实零值.</summary>
        internal void Normalize()
        {
            // 只使用宿主当时提供的地区, 语言与国家各自保留.
            Country = AdCountry.Normalize(Country);

            // 计数和时长中的真实零值仍然有效.
            if (InstallDays < 0) InstallDays = null;
            if (ActiveDays7D < 0 || ActiveDays7D > 7) ActiveDays7D = null;
            if (SessionSeconds < 0) SessionSeconds = null;
            if (TodayPlayTime < 0) TodayPlayTime = null;
        }
    }
}
