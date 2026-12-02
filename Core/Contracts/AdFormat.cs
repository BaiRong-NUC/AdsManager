namespace LSFramework.Ads.Contracts
{
    /// <summary>
    /// 全屏广告格式. 已上线的 ls_ad_show 事件使用枚举名作为 ad_format, 名称和值沿用旧版约定.
    /// </summary>
    public enum AdFormat
    {
        // ReSharper disable InconsistentNaming
        INTER = 0,
        REWARDED = 1,
        APPOPEN = 2
        // ReSharper restore InconsistentNaming
    }
}
