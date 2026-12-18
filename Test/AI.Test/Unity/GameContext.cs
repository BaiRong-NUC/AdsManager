using System;
using System.Collections.Generic;
using System.Threading;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>在测试线程按帧投递平台通知与预测结果, 允许在任务完成和主线程采用之间插入业务操作.</summary>
    internal sealed class GameContext : SynchronizationContext
    {
        private readonly Queue<Action> _pending = new(); // 等待主线程推进的回调.

        /// <summary>等待主线程处理的模拟平台事件数.</summary>
        internal int PendingCount => this._pending.Count;

        /// <summary>记录一次异步投递, 等待测试推进主线程.</summary>
        /// <param name="d">要执行的回调.</param>
        /// <param name="state">传给回调的状态.</param>
        public override void Post(SendOrPostCallback d, object state)
        {
            this._pending.Enqueue(() => d(state));
        }

        /// <summary>执行队首事件, 保留此次执行期间新增的后续事件.</summary>
        internal void Advance()
        {
            this._pending.Dequeue().Invoke();
        }
    }
}
