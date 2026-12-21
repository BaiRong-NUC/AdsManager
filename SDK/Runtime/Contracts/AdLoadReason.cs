namespace LSFramework.Ads.Contracts
{
    /// <summary>发起真实加载请求的原因.</summary>
    public enum AdLoadReason
    {
        Startup, // 初始化预加载.
        Preload, // 主动预加载.
        Closed, // 正常关闭后补货.
        Expired, // 库存过期后补货.
        DisplayFailed, // 展示失败后补货.
        Retry, // 加载失败后重试.
        LowerTier, // 当前预测轮次尝试更低的价格梯度.
        ProbeRecovery, // 未正常关闭的上探结束后恢复常规需求.
        ProbeNormal // 上探高档加载失败后, 同决策回到提价前的常规档.
    }
}
