using System;
using System.Collections.Concurrent;
using System.Threading;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking
{
    /// <summary>将授权后的明细按顺序交给宿主. 单独的有界队列隔离慢写入, 文件与广告出口各自独立.</summary>
    internal sealed class AdTrainingDispatcher : IConditionalSnapshotSink, IDisposable
    {
        private const int Capacity = 512; // 与本地事件队列相同的积压上限.
        private readonly BlockingCollection<(AdEvent Item, long Epoch)> _pending = new BlockingCollection<(AdEvent, long)>(Capacity); // 待交付的只读事件.
        private readonly IAdDecisionSnapshotSink _sink; // 宿主拥有的训练接收器.
        private readonly Func<bool> _canSend; // 运行中可撤销的授权检查, 可在后台读取.
        private readonly Thread _worker; // 串行交付, 避免并发写入打乱顺序.
        private long _epoch; // 发现授权失效后作废尚未交付的旧批次.
        private int _closed; // 退出或初始化失败后拒绝新入队.
        private int _dropped; // 队列满或接收器异常造成的丢弃数.

        /// <summary>绑定接收器和动态授权, 仅由配置了训练明细的宿主创建.</summary>
        /// <param name="sink">负责消费训练事件的宿主实现.</param>
        /// <param name="canSend">每次采样、入队和交付时读取的授权判断.</param>
        internal AdTrainingDispatcher(IAdDecisionSnapshotSink sink, Func<bool> canSend)
        {
            this._sink = sink;
            this._canSend = canSend;
            this._worker = new Thread(Deliver) { IsBackground = true, Name = "AdsTraining" };
            this._worker.Start();
        }

        /// <summary>授权异常按拒绝处理, 已入队的旧事件在后续恢复授权时也不补发.</summary>
        /// <returns>允许本次处理时为真.</returns>
        public bool CanCapture()
        {
            try
            {
                if (this._canSend())
                    return true;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"训练明细授权检查失败, 跳过本次交付. {exception}");
            }
            Interlocked.Increment(ref this._epoch);
            return false;
        }

        /// <summary>按当前采集顺序非阻塞入队, 不在广告回调中执行训练写入.</summary>
        /// <param name="adEvent">与本地 JSONL 共用事件 ID 的只读快照.</param>
        public void Track(AdEvent adEvent)
        {
            var epoch = Interlocked.Read(ref this._epoch);
            if (Volatile.Read(ref this._closed) != 0 || !CanCapture())
                return;

            // 退出可能与入队并发, 队列关闭后直接结束, 无需让业务等待后台接收器.
            try
            {
                if (!this._pending.TryAdd((adEvent, epoch)))
                    ReportLoss(adEvent, "队列已满");
            }
            catch (InvalidOperationException exception)
            {
                ReportLoss(adEvent, $"队列已关闭. {exception}");
            }
        }

        /// <summary>依次交付仍获授权的事件. 单条写入异常不影响下一条, 重传由接收端沿用 EventId 去重.</summary>
        private void Deliver()
        {
            foreach (var pending in this._pending.GetConsumingEnumerable())
            {
                if (!CanCapture() || pending.Epoch != Interlocked.Read(ref this._epoch))
                    continue;

                // 接收器可能写文件或调用宿主传输队列, 始终在主线程之外执行.
                try
                {
                    this._sink.Track(pending.Item);
                }
                catch (Exception exception)
                {
                    ReportLoss(pending.Item, $"写入异常. {exception}");
                }
            }
            this._pending.Dispose();
        }

        /// <summary>限制持续失败时的日志量, 保留首次及每百条失败的定位信息.</summary>
        /// <param name="item">丢失事件.</param>
        /// <param name="reason">失败原因.</param>
        private void ReportLoss(AdEvent item, string reason)
        {
            var count = Interlocked.Increment(ref this._dropped);
            if (count == 1 || count % 100 == 0)
                AdsLog.Warn($"训练明细未交付, eventId={item.EventId}, dropped={count}, {reason}");
        }

        /// <summary>停止入队并限时等待已授权的明细交付. 宿主自行管理接收器生命周期.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._closed, 1) != 0)
                return;
            this._pending.CompleteAdding();
            if (Thread.CurrentThread != this._worker && !this._worker.Join(TimeSpan.FromSeconds(2)))
            {
                Interlocked.Increment(ref this._epoch);
                AdsLog.Warn("训练接收器退出等待超时, 取消尚未交付的明细.");
            }
        }
    }
}
