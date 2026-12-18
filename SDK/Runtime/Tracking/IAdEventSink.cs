using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tracking
{
    /// <summary>自定义接收器显式订阅决策前后候选明细, 普通埋点无需实现.</summary>
    public interface IAdDecisionSnapshotSink : IAdEventSink { }

    /// <summary>只订阅模型输入和两次库存状态的出口, 无需查询每档底价.</summary>
    internal interface ICompactSnapshotSink : IAdEventSink
    {
        bool NeedsSnapshot { get; } // 初始化时由出口的策略开关决定.
    }

    /// <summary>广告事件输出接口, 由宿主注入具体接收器.</summary>
    public interface IAdEventSink
    {
        /// <summary>按采集顺序接收事件, 耗时写入应由接收器自行排队.</summary>
        /// <param name="adEvent">各接收器共享的只读事件快照.</param>
        void Track(AdEvent adEvent);
    }
}
