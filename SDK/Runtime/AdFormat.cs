namespace LSFramework.Ads
{
    /// <summary>
    /// 全屏广告格式. 远程事件使用枚举名作为 ad_format, 本地统计和模型快照使用数值.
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
