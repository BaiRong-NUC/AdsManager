#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Utils.Scheduling
{
    /// <summary>按 Unity 主线程帧号执行初始化步骤, 释放后丢弃尚未到期的回调.</summary>
    public sealed class UnityFrameScheduler : IFrameScheduler
    {
        private sealed class FrameEntry
        {
            internal int DueFrame; // 到达该逻辑帧号后执行.
            internal Action Callback; // 到期回调, 执行或释放后清空.
        }

        private readonly List<FrameEntry> _pending = new List<FrameEntry>(); // 等待到期的帧任务.
        private int _currentFrame; // 调度器创建后的逻辑帧号.
        private bool _running; // 是否已有帧循环在等待 UnityEngine.Awaitable.
        private bool _disposed; // 释放后停止推进新任务.

        /// <summary>安排一个帧任务, 零帧在当前调用内执行.</summary>
        /// <param name="frames">等待的非负帧数.</param>
        /// <param name="callback">到期时在主线程执行的操作.</param>
        public void Schedule(int frames, Action callback)
        {
            // 参数错误属于调用方编程问题, 明确抛出便于定位.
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

            // 零帧步骤属于当前帧, 同步执行以保持原有初始化时序.
            if (frames == 0)
            {
                InvokeSafely(callback);
                return;
            }

            bool startLoop;
            lock (this._pending)
            {
                this._pending.Add(new FrameEntry
                {
                    DueFrame = this._currentFrame + frames,
                    Callback = callback
                });
                startLoop = !this._running;
                this._running = true;
            }

            if (startLoop)
                _ = this.RunLoopAsync();
        }

        /// <summary>等待引擎逐帧推进并执行到期回调, 回调异常只结束本次回调.</summary>
        /// <returns>调度器释放或没有待执行任务时结束的任务.</returns>
        private async Task RunLoopAsync()
        {
            try
            {
                while (!this._disposed)
                {
                    // 引擎等待失败时仍通过 Unity 主线程上下文让出一次更新, 防止已入队的启动步骤永久挂起.
                    try
                    {
                        await UnityEngine.Awaitable.NextFrameAsync();
                    }
                    catch (Exception exception)
                    {
                        if (this._disposed)
                            break;
                        AdsLog.Warn($"Unity 下一帧等待失败, 改用主线程排队推进本帧. {exception}");
                        await Task.Yield();
                    }
                    if (this._disposed)
                        break;

                    // 先按登记顺序取出本帧到期任务, 不持锁执行外部回调.
                    var due = new List<Action>();
                    lock (this._pending)
                    {
                        this._currentFrame++;
                        for (var index = 0; index < this._pending.Count;)
                        {
                            if (this._pending[index].DueFrame <= this._currentFrame)
                            {
                                due.Add(this._pending[index].Callback);
                                this._pending.RemoveAt(index);
                            }
                            else
                            {
                                index++;
                            }
                        }
                    }

                    foreach (var callback in due)
                    {
                        if (this._disposed)
                            break;
                        InvokeSafely(callback);
                    }

                    // 回调中可以继续安排新步骤, 只有队列为空时帧循环才退出.
                    lock (this._pending)
                    {
                        if (this._pending.Count == 0)
                        {
                            this._running = false;
                            return;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                AdsLog.Error($"Unity 帧调度循环异常, 停止剩余初始化步骤. {exception}");
            }
            finally
            {
                lock (this._pending)
                {
                    this._running = false;
                }
            }
        }

        /// <summary>执行一个帧回调并隔离异常, 防止中断后续帧步骤.</summary>
        /// <param name="callback">到期回调.</param>
        private static void InvokeSafely(Action callback)
        {
            try
            {
                callback();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"帧回调异常, 本次步骤结束. {exception}");
            }
        }

        /// <summary>停止帧循环并清空尚未到期的任务.</summary>
        public void Dispose()
        {
            this._disposed = true;
            lock (this._pending)
            {
                this._pending.Clear();
            }
        }
    }
}
#endif
