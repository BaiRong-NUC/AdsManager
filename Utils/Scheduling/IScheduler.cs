using System;

namespace LSFramework.Ads.Utils.Scheduling
{
    /// <summary>提供同一次运行内的计时和一次性调度. 调用方只持有自己任务的取消句柄.</summary>
    public interface IScheduler
    {
        /// <summary>从调度器创建起经过的时间, 仅用于本次运行内的时间差计算.</summary>
        TimeSpan Elapsed { get; }

        /// <summary>等待指定时间后向宿主上下文投递一次回调. 零延迟也需要排队.</summary>
        /// <param name="delay">非负等待时间, 最长为 int.MaxValue 毫秒.</param>
        /// <param name="callback">宿主开始处理任务时执行的操作.</param>
        /// <returns>调用 Dispose 可取消等待中或已排队的任务, 不会中断已开始的回调.</returns>
        IDisposable Schedule(TimeSpan delay, Action callback);
    }
}
