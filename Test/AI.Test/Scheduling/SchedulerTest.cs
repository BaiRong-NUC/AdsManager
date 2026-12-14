using System;
using System.Collections.Concurrent;
using System.Threading;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Tests.AI.Test.Scheduling
{
    internal static class SchedulerTest
    {
        /// <summary>模拟长时间等待, 检查到期边界、单项取消和回调内再次调度.</summary>
        internal static void AdvanceManualClock()
        {
            // 同时登记两个半小时后到期的任务, 仅取消其中一个.
            using var scheduler = new ManualScheduler();
            var calls = 0;
            var delay = TimeSpan.FromMinutes(30);
            var cancelled = scheduler.Schedule(delay, () => calls += 100);
            cancelled.Dispose();
            cancelled.Dispose();
            SchedulePair(scheduler, delay, TimeSpan.FromMinutes(1), () => calls++);

            // 到期前没有调用, 边界时只执行保留的任务, 随后再执行它登记的后继.
            scheduler.AdvanceBy(TimeSpan.FromMinutes(29));
            TestAssert.That(calls == 0, "未到期时不应执行任务.");
            scheduler.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(calls == 1 && scheduler.Elapsed == delay, "到期时应仅执行未取消的任务.");
            scheduler.AdvanceBy(delay);
            TestAssert.That(calls == 2, "跨过后继任务到期点后应恰好执行一次.");
        }

        /// <summary>只通过公共接口在首次回调内安排后继, 验证回调可以再次调度.</summary>
        /// <param name="scheduler">当前用例提供的调度接口.</param>
        /// <param name="firstDelay">首次调用前的等待时间.</param>
        /// <param name="nextDelay">首次调用后到第二次调用的间隔.</param>
        /// <param name="callback">两次到期时执行的计数操作.</param>
        private static void SchedulePair(IScheduler scheduler, TimeSpan firstDelay, TimeSpan nextDelay, Action callback)
        {
            scheduler.Schedule(firstDelay, () =>
            {
                callback();
                scheduler.Schedule(nextDelay, callback);
            });
        }

        /// <summary>使用真实等待和可控宿主队列验证线程归属及排队后的取消.</summary>
        internal static void DispatchOnHost()
        {
            // 正延迟到期后先等待投递, 宿主尚未处理队列时不能执行回调.
            using var context = new QueueContext();
            using var scheduler = new Scheduler(context);
            var started = scheduler.Elapsed;
            var thread = 0;
            var calls = 0;
            var handle = scheduler.Schedule(TimeSpan.FromMilliseconds(20), () =>
            {
                thread = Environment.CurrentManagedThreadId;
                calls++;
            });
            var queued = context.Take();
            TestAssert.That(calls == 0 && scheduler.Elapsed > started, "等待结束后应只投递至宿主队列.");

            // 重放同一条投递, 已领取的回调不能再执行, 完成后的取消也应安全.
            queued();
            queued();
            handle.Dispose();
            TestAssert.That(calls == 1 && thread == Environment.CurrentManagedThreadId, "回调应在宿主线程执行一次.");

            // 零延迟也必须先排队, 即使已经投递, 取消后处理旧消息也不能调用业务代码.
            var cancelled = scheduler.Schedule(TimeSpan.Zero, () => calls++);
            var stale = context.Take();
            cancelled.Dispose();
            cancelled.Dispose();
            stale();
            TestAssert.That(calls == 1, "已投递任务取消后仍然执行.");
        }

        /// <summary>验证单次回调异常、重入调度及退出对等待和排队任务的影响.</summary>
        internal static void StopPendingTasks()
        {
            using var context = new QueueContext();
            var scheduler = new Scheduler(context);
            var calls = 0;

            // 先取消长等待, 再模拟业务异常, 后续回调仍可继续创建任务.
            var waiting = scheduler.Schedule(TimeSpan.FromMilliseconds(30), () => calls++);
            waiting.Dispose();
            scheduler.Schedule(TimeSpan.Zero, () => throw new InvalidOperationException("模拟回调失败."));
            SchedulePair(scheduler, TimeSpan.Zero, TimeSpan.Zero, () => calls++);
            context.Take()();
            context.Take()();
            TestAssert.That(calls == 1, "回调异常不应影响后续任务, 嵌套任务也不能同步执行.");

            // 后继已经排队, 另一条仍在等待. 退出后即使继续处理旧队列也不能回调.
            scheduler.Schedule(TimeSpan.FromMilliseconds(30), () => calls++);
            scheduler.Dispose();
            scheduler.Dispose();
            context.Take()();
            TestAssert.That(calls == 1, "退出后仍执行了旧任务.");

            // 旧调度器不能用于下一次会话.
            try
            {
                scheduler.Schedule(TimeSpan.Zero, () => calls++);
                TestAssert.That(false, "释放后应拒绝新任务.");
            }
            catch (ObjectDisposedException)
            {
                // 等到两条已取消的真实延迟均已过期, 确认没有新增投递.
                context.AssertNoPost();
            }
        }

        /// <summary>允许等待线程投递消息, 由测试线程决定何时执行.</summary>
        private sealed class QueueContext : SynchronizationContext, IDisposable
        {
            private readonly BlockingCollection<Action> _queue = new(); // 后台投递后等待测试线程领取的操作.

            /// <summary>将可能来自后台线程的投递转换为可重放操作.</summary>
            /// <param name="d">收到的回调.</param>
            /// <param name="state">回调对应的任务标识.</param>
            public override void Post(SendOrPostCallback d, object state)
            {
                this._queue.Add(() => d(state));
            }

            /// <summary>限时等待下一次投递, 防止调度失败时测试一直阻塞.</summary>
            /// <returns>尚未执行的队列操作.</returns>
            internal Action Take()
            {
                TestAssert.That(this._queue.TryTake(out var action, 5000), "等待宿主队列投递超时.");
                return action;
            }

            /// <summary>等待超过本用例的短延迟, 检查已取消的等待是否仍然投递.</summary>
            internal void AssertNoPost()
            {
                TestAssert.That(!this._queue.TryTake(out _, 100), "取消等待或释放调度器后仍有新投递.");
            }

            /// <summary>释放测试队列.</summary>
            public void Dispose()
            {
                this._queue.Dispose();
            }
        }
    }
}
