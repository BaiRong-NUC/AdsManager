namespace LSFramework.Ads.Configuration
{
    /// <summary>指定 SDK 就绪时一种广告格式首轮请求的档位.</summary>
    public enum AdStartupPreloadMode
    {
        /// <summary>仅请求最高档, 失败时按路由回到基准档.</summary>
        HighestOnly = 0,

        /// <summary>先请求基准档, 随即请求最高档. 只有一档时请求一次.</summary>
        BaseAndHighest = 1
    }
}
