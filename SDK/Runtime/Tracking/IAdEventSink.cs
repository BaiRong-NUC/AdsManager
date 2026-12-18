using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tracking
{
    /// <summary>自定义接收器显式订阅决策前后候选明细, 普通埋点无需实现.</summary>
    public interface IAdDecisionSnapshotSink : IAdEventSink { }

    /// <summary>运行中可暂停的订阅, 仅此类订阅存在时允许在未授权期间跳过候选采样.</summary>
    internal interface IConditionalSnapshotSink : IAdDecisionSnapshotSink
    {
        /// <summary>检查本次明细订阅是否有效.</summary>
        /// <returns>允许本次候选采样时为真.</returns>
        bool CanCapture();
    }

    /// <summary>广告事件输出接口, 由宿主注入具体接收器.</summary>
    public interface IAdEventSink
    {
        /// <summary>按采集顺序接收事件, 耗时写入应由接收器自行排队.</summary>
        /// <param name="adEvent">各接收器共享的只读事件快照.</param>
        void Track(AdEvent adEvent);
    }
}
