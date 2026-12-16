using System;
using System.Collections.Generic;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>仅在内存中保留事件, 可模拟接收期间的异常和重入.</summary>
    internal sealed class RecordingAdEventSink : IAdDecisionSnapshotSink
    {
        internal List<AdEvent> Events { get; } = new(); // 按实际收到的顺序保留事件.
        internal Action<AdEvent> OnTrack { private get; set; } // 记录后执行的场景回调.

        /// <summary>先记录投递尝试, 再模拟外部接收器的行为.</summary>
        /// <param name="adEvent">采集器发来的事件快照.</param>
        public void Track(AdEvent adEvent)
        {
            Events.Add(adEvent);
            OnTrack?.Invoke(adEvent);
        }
    }
}
