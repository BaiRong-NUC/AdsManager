namespace LSFramework.Ads.Flow.Show
{
    /// <summary>一次展示请求的最终业务结果. 游戏只在 Rewarded 时兑现本次奖励.</summary>
    public enum AdShowResult
    {
        Failed, // 请求被拦截、展示异常或未确认展示就关闭.
        Dismissed, // 确认展示后正常关闭, 未收到有效奖励.
        Rewarded // 激励平台已确认本次奖励, 同一请求只交付一次.
    }
}
