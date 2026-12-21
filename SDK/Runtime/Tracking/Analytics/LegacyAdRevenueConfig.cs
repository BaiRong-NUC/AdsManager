namespace LSFramework.Ads.Tracking.Analytics
{
    /// <summary>宿主选择接入原有 Taichi 和 Adjust 收益时提供的配置. 缺省只投递标准广告事件.</summary>
    public sealed class LegacyAdRevenueConfig
    {
        public string BalanceKey { get; set; } = "tmp_value"; // 沿用 Ant 历史版本的未满阈值余额键.
        public double ThresholdUsd { get; set; } = 0.01d; // 与既有 Total_Ads_Revenue_001 的美元触发值一致.
    }
}
