using System;

namespace LSFramework.Ads.Utils.Scheduling
{
    /// <summary>按宿主帧推进初始化步骤的调度抽象, 所有回调都在宿主主线程执行.</summary>
    public interface IFrameScheduler : IDisposable
    {
        /// <summary>在指定帧数后的主线程执行一次回调.</summary>
        /// <param name="frames">等待的非负帧数, 零表示在当前调用内执行.</param>
        /// <param name="callback">到期时执行的操作.</param>
        void Schedule(int frames, Action callback);
    }
}
