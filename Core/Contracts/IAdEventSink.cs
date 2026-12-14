using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Contracts
{
    /// <summary>广告事件输出接口, 由宿主注入具体接收器.</summary>
    public interface IAdEventSink
    {
        /// <summary>按采集顺序接收事件, 耗时写入应由接收器自行排队.</summary>
        /// <param name="adEvent">各接收器共享的只读事件快照.</param>
        void Track(AdEvent adEvent);
    }
}
