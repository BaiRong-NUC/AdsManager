namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>全屏适配器可见的单次展示输入和回调. 库存、备货与游戏结果均由流程层处理.</summary>
    public interface IAdPresentation
    {
        AdFormat Format { get; } // 当前展示格式.
        string AdUnitId { get; } // 实际占用的单元.
        string Placement { get; } // 宿主传入的业务版位.
        string LoadedCreative { get; } // 加载阶段可用的素材线索.
        string LoadedNetwork { get; } // 加载阶段可用的网络线索.
        bool WasDisplayed { get; } // 是否已收到本次展示确认.
        bool IsWaitingForReward { get; } // 隐藏后是否仍处于单帧补奖窗口.

        /// <summary>确认展示, 允许结算已归属的提前收入.</summary>
        void OnDisplayed();

        /// <summary>记录本次展示的有效点击.</summary>
        void OnAdClicked();

        /// <summary>通知原会话收到奖励.</summary>
        void OnRewardReceived();

        /// <summary>隐藏时请求延迟结算激励, 由会话判断是否需要等待.</summary>
        /// <returns>需要等待下一帧时为真.</returns>
        bool TryBeginRewardWait();

        /// <summary>结束本次展示并交付唯一业务结果.</summary>
        void OnAdClosed();

        /// <summary>接收平台提供的通用错误信息, 仅首次失败触发恢复.</summary>
        /// <param name="errorCode">平台错误码, 未提供时为空.</param>
        /// <param name="errorMessage">平台错误说明, 未提供时为空.</param>
        /// <param name="info">平台展示失败时提供的渠道与估值.</param>
        void OnAdDisplayFailed(int? errorCode = null, string errorMessage = null, AdPlatformInfo info = default);

        /// <summary>锁定通过素材核对的原始收入, 并保留提前到账时间.</summary>
        /// <param name="usd">有效单次美元收入.</param>
        /// <param name="network">本次回调的广告网络.</param>
        /// <param name="precision">平台收入精度.</param>
        /// <param name="receivedUtcMs">提前到账的原始时间, 为空时由采集时钟读取.</param>
        void OnRevenuePaid(double usd, string network, string precision, long? receivedUtcMs = null);
    }
}
