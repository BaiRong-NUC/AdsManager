using System;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Utils.Scheduling
{
    /// <summary>离线模拟默认调度器, 将帧步骤同步展开以保持旧入口的同步备货行为.</summary>
    public sealed class ImmediateFrameScheduler : IFrameScheduler
    {
        private bool _disposed; // 释放后拒绝继续安排步骤.

        /// <summary>立即执行帧回调, 不等待真实引擎帧.</summary>
        /// <param name="frames">非负帧数, 本实现不延迟执行.</param>
        /// <param name="callback">要执行的操作.</param>
        public void Schedule(int frames, Action callback)
        {
            if (frames < 0)
            {
                AdsLog.Error($"帧调度失败, 帧数不能为负, frames={frames}.");
                throw new ArgumentOutOfRangeException(nameof(frames));
            }
            if (callback == null)
            {
                AdsLog.Error("帧调度失败, 回调不能为空.");
                throw new ArgumentNullException(nameof(callback));
            }
            if (this._disposed)
                return;

            callback();
        }

        /// <summary>停止接收新的帧回调.</summary>
        public void Dispose()
        {
            this._disposed = true;
        }
    }
}
