namespace LSFramework.Ads.Tracking
{
    /// <summary>与全屏广告独立的 Banner 收益接收器. 使用自定义 Tracking.Sink 时可同时实现此接口.</summary>
    public interface IBannerRevenueSink
    {
        /// <summary>接收一次已展示 Banner 的有效收入, 自动刷新后重新开始计收.</summary>
        /// <param name="adUnitId">本次实际展示的 Banner 单元.</param>
        /// <param name="placement">本次初始化配置的版位.</param>
        /// <param name="network">广告网络, 平台未提供时为空.</param>
        /// <param name="usd">单次非负有限美元收入, 允许真实零值.</param>
        void TrackBannerRevenue(string adUnitId, string placement, string network, double usd);
    }
}
