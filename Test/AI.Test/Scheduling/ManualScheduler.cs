using System;
using System.Collections.Generic;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Tests.AI.Test.Scheduling
{
    /// <summary>由测试线程手动推进时间, 相同到期时间按登记顺序处理.</summary>
    internal sealed class ManualScheduler : IScheduler, IDisposable
    {
        private readonly PriorityQueue<Entry, (TimeSpan Due, long Order)> _queue = new(); // 按到期时间和登记顺序排序的模拟任务.
        private long _order; // 区分同时到期任务的登记序号.
        private bool _disposed; // 模拟调度器是否已停止接收新任务.

        /// <summary>从零开始的模拟运行时间.</summary>
        public TimeSpan Elapsed { get; private set; }

        /// <summary>将当前模拟时间作为采集器和平台共用的毫秒时钟.</summary>
        /// <returns>从起点到本次读取的完整毫秒数.</returns>
        internal long ReadMilliseconds() => Elapsed.Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>登记任务, 即使延迟为零也要等测试推进队列.</summary>
        /// <param name="delay">模拟等待时间.</param>
        /// <param name="callback">到期时执行的操作.</param>
        /// <returns>取消本次回调的句柄.</returns>
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            // 保持与正式调度器一致的输入范围.
            ObjectDisposedException.ThrowIf(this._disposed, this);
            ArgumentNullException.ThrowIfNull(callback);
            ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(delay, TimeSpan.FromMilliseconds(int.MaxValue));

            // 用登记顺序区分同一时刻到期的任务.
            var entry = new Entry(callback);
            this._queue.Enqueue(entry, (Elapsed + delay, this._order++));
            return entry;
        }

        /// <summary>推进到指定时刻, 依次执行途中到期且未取消的任务.</summary>
        /// <param name="duration">本次前进的非负时间差.</param>
        internal void AdvanceBy(TimeSpan duration)
        {
            // 逐个到期点推进, 使回调中新建的延迟任务从实际触发时刻开始计时.
            ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
            var target = Elapsed + duration;
            while (this._queue.TryPeek(out _, out var priority) && priority.Due <= target)
            {
                Elapsed = priority.Due;
                var entry = this._queue.Dequeue();
                var callback = entry.Callback;
                entry.Dispose();

                // 已取消的条目不再持有回调, 单次业务异常不影响后续任务.
                try
                {
                    callback?.Invoke();
                }
                catch (Exception exception)
                {
                    AdsLog.Error($"模拟调度回调异常, 继续处理其他任务. {exception}");
                }
            }

            Elapsed = target;
        }

        /// <summary>停止接收新任务并释放等待中的回调.</summary>
        public void Dispose()
        {
            this._disposed = true;
            while (this._queue.TryDequeue(out var entry, out _))
                entry.Dispose();
        }

        /// <summary>测试用的单项取消句柄.</summary>
        private sealed class Entry : IDisposable
        {
            internal Action Callback { get; private set; } // 尚未执行的操作, 取消时清空.

            /// <summary>保存尚未处理的模拟回调.</summary>
            /// <param name="callback">到期时执行的操作.</param>
            internal Entry(Action callback)
            {
                Callback = callback;
            }

            /// <summary>清除回调, 重复取消不改变队列中其他任务.</summary>
            public void Dispose()
            {
                Callback = null;
            }
        }
    }
}
