namespace LSFramework.Ads.Contracts
{
    /// <summary>
    /// 全屏广告格式. 游戏埋点使用枚举名上报, 名称和值沿用旧版约定.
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
