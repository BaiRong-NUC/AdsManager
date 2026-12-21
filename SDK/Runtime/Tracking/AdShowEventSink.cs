using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tracking
{
    /// <summary>按现有分发顺序通知宿主, 业务回调异常由 AdTracker 独立处理.</summary>
    internal sealed class AdShowEventSink : IAdEventSink
    {
        private readonly AdTrackingOptions _options; // 每次投递重新读取游戏授权状态和订阅回调.

        /// <summary>绑定此次初始化的游戏统计配置.</summary>
        /// <param name="options">持有授权检查与业务订阅的配置.</param>
        internal AdShowEventSink(AdTrackingOptions options)
        {
            this._options = options;
        }

        /// <summary>只交付原展示可以确认的业务事件. 未展示即关闭的机会没有展示时长.</summary>
        /// <param name="adEvent">已经固定真实库存、对局与展示标识的事件快照.</param>
        public void Track(AdEvent adEvent)
        {
            // 正常关闭与点击需要从确认展示起计时. 收益即使晚于关闭也按原展示交付.
            var deliver = adEvent.EventType switch
            {
                AdEventType.ShowSucceeded => true,
                AdEventType.ShowClicked => true,
                AdEventType.ShowClosed => adEvent.Data.ShowDurationMs.HasValue,
                AdEventType.RevenuePaid => true,
                _ => false
            };

            // 与自定义广告出口分开检查授权, 游戏接收业务事件无需重新发送 SDK 七个点位.
            if (deliver && this._options.CanSend?.Invoke() == true)
                this._options.OnShowEvent?.Invoke(adEvent);
        }
    }
}
