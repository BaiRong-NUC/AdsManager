namespace LSFramework.Ads.Tracking.Events
{
    /// <summary>广告生命周期事件, 区分业务请求、平台调用与实际结果.</summary>
    public enum AdEventType
    {
        DecisionSelected = 1, // 正式采用目标档位.
        DecisionResolved, // 确认本轮目标是否可用.
        LoadRequested, // 即将向平台发出实际加载请求.
        LoadSucceeded, // 平台确认加载成功.
        LoadFailed, // 平台加载失败或调用抛错.
        LoadRetryScheduled, // 成功登记重试任务.
        LoadRetryCancelled, // 取消尚未执行的重试.
        InventoryExpired, // 平台复核确认已缓存的广告失效.
        ShowRequested, // 收到业务展示请求.
        ShowRejected, // 提交平台前请求被拦截.
        ShowSubmitted, // 即将调用平台展示接口.
        ShowSucceeded, // 平台确认实际展示.
        ShowFailed, // 平台展示失败或调用抛错.
        ShowClosed, // 平台报告正常关闭.
        RewardReceived, // 收到首次有效奖励.
        RevenuePaid, // 收到可归属到展示的收益.
        RevenueUnmatched, // 收到无法可靠归属的收益.
        ShowClicked // 确认展示后收到一次点击, 序号从本次展示的 1 开始.
    }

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

    /// <summary>展示请求未提交平台的原因.</summary>
    public enum AdRejectReason
    {
        NoInventory, // 没有可用库存.
        FullScreenBusy, // 全屏展示权已被占用.
        FormatDisabled, // 当前格式未启用.
        SdkNotReady // 已受理初始化, 平台尚未通知可以加载和展示.
    }
}
