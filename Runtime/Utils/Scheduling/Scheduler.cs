using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Utils.Scheduling
{
    /// <summary>使用单调时钟计时, 将到期任务投递至宿主提供的同步上下文.</summary>
    public sealed class Scheduler : IScheduler, IDisposable
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew(); // 本次运行内计算时间差的单调时钟.
        private readonly SynchronizationContext _context; // 接收已到期任务的宿主线程上下文.
        private readonly Dictionary<PendingTask, Action> _pending = new Dictionary<PendingTask, Action>(); // 等待中或已排队但尚未执行的回调.
        private bool _disposed; // 调度器是否已停止接收新任务.

        /// <summary>从调度器创建起经过的时间.</summary>
        public TimeSpan Elapsed => this._clock.Elapsed;

        /// <summary>绑定由宿主负责处理投递队列的上下文.</summary>
        /// <param name="context">宿主线程的同步上下文, Post 应将任务排队执行.</param>
        public Scheduler(SynchronizationContext context)
        {
            if (context == null)
            {
                AdsLog.Error("创建调度器失败, 缺少宿主同步上下文.");
                throw new ArgumentNullException(nameof(context));
            }

            this._context = context;
        }

        /// <summary>登记一次性任务, 到期后仍允许在宿主执行前取消.</summary>
        /// <param name="delay">非负等待时间, 最长为 int.MaxValue 毫秒.</param>
        /// <param name="callback">由宿主线程执行的回调.</param>
        /// <returns>可重复释放的单任务取消句柄.</returns>
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            // 拒绝负数和超出 Task.Delay 范围的时间, 正的毫秒小数向上取整.
            if (delay < TimeSpan.Zero || delay > TimeSpan.FromMilliseconds(int.MaxValue))
            {
                AdsLog.Error($"调度失败, 延迟时间超出范围, delay={delay}.");
                throw new ArgumentOutOfRangeException(nameof(delay));
            }

            if (callback == null)
            {
                AdsLog.Error("调度失败, 回调不能为空.");
                throw new ArgumentNullException(nameof(callback));
            }

            // 登记与创建等待任务一起完成, 避免退出时漏掉刚创建的任务.
            PendingTask pending;
            Task wait;
            lock (this._pending)
            {
                if (this._disposed)
                {
                    AdsLog.Error("调度器已释放, 拒绝新增任务.");
                    throw new ObjectDisposedException(nameof(Scheduler));
                }

                pending = new PendingTask(this);
                wait = Task.Delay((int)Math.Ceiling(delay.TotalMilliseconds), pending.Cancellation.Token);
                this._pending.Add(pending, callback);
            }

            // 在锁外投递, 零延迟也通过 Post 进入队列.
            _ = PostWhenReadyAsync(wait, pending);
            return pending;
        }

        /// <summary>等待完成后只投递任务标识, 取消时无需等宿主清空队列即可释放业务回调.</summary>
        /// <param name="wait">已经绑定取消令牌的等待任务.</param>
        /// <param name="pending">本次等待对应的句柄.</param>
        /// <returns>等待和投递结束时完成的任务.</returns>
        private async Task PostWhenReadyAsync(Task wait, PendingTask pending)
        {
            try
            {
                // 等待阶段不占用宿主线程, 实际回调统一交给指定上下文.
                await wait.ConfigureAwait(false);
                this._context.Post(Execute, pending);
            }
            catch (OperationCanceledException) when (wait.IsCanceled)
            {
                // 主动取消或退出时, 取消方已经移除登记并负责释放资源.
            }
            catch (Exception exception)
            {
                pending.Dispose();
                AdsLog.Error($"延迟任务投递失败, 已取消本次任务. {exception}");
            }
        }

        /// <summary>宿主处理队列时领取回调, 跳过已取消或已完成的任务.</summary>
        /// <param name="state">投递时传入的任务句柄.</param>
        private void Execute(object state)
        {
            // 执行和取消争用同一条登记, 先移除者获得处理权.
            var pending = (PendingTask)state;
            Action callback;
            lock (this._pending)
            {
                if (!this._pending.Remove(pending, out callback))
                    return;
            }

            // 业务回调可以继续调度或释放调度器, 不持锁调用外部代码.
            pending.Cancellation.Dispose();
            try
            {
                callback();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"延迟任务回调异常, 本次执行结束. {exception}");
            }
        }

        /// <summary>先禁止新增任务并清空登记, 再取消等待, 已投递的任务也将失效.</summary>
        public void Dispose()
        {
            // 一次性取走剩余任务, 与单项取消和宿主领取互斥.
            List<PendingTask> remaining;
            lock (this._pending)
            {
                if (this._disposed)
                    return;

                this._disposed = true;
                remaining = new List<PendingTask>(this._pending.Keys);
                this._pending.Clear();
            }

            // 取消可能同步唤醒等待方, 在锁外释放各自的令牌源.
            foreach (var pending in remaining)
                pending.CancelWait();
        }

        /// <summary>仅允许持有者取消当前任务.</summary>
        private sealed class PendingTask : IDisposable
        {
            private readonly Scheduler _owner; // 登记本任务并管理其回调的调度器.
            internal CancellationTokenSource Cancellation { get; } = new CancellationTokenSource(); // 仅用于中止本任务的等待.

            /// <summary>绑定登记该任务的调度器.</summary>
            /// <param name="owner">持有待执行回调的调度器.</param>
            internal PendingTask(Scheduler owner)
            {
                this._owner = owner;
            }

            /// <summary>仅首次取消且尚未领取时移除回调.</summary>
            public void Dispose()
            {
                // 已开始执行或由宿主统一清理的任务不再重复释放.
                lock (this._owner._pending)
                {
                    if (!this._owner._pending.Remove(this))
                        return;
                }

                CancelWait();
            }

            /// <summary>移除登记后终止等待并释放令牌源.</summary>
            internal void CancelWait()
            {
                Cancellation.Cancel();
                Cancellation.Dispose();
            }
        }
    }
}
