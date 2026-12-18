using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking
{
    /// <summary>每次管理器运行共享一个采集器, 各格式共用事件顺序和关联标识空间.</summary>
    public sealed class AdTracker
    {
        private readonly IAdEventSink[] _sinks; // 初始化时固定的接收器列表.
        private readonly Func<long> _utcNow; // 用于真实事件与决策快照的同源 UTC 毫秒时钟.
        private readonly Queue<AdEvent> _pending = new Queue<AdEvent>(); // 分发期间新到达的事件, 同时保护分发状态.
        private long _sequence; // 最近一次入队的事件序号.
        private long _dispatchedSequence; // 已开始向统计和其他接收器分发的最新事件序号.
        private long _requestNumber; // 各类业务关联标识共享的递增编号.
        private bool _dispatching; // 是否已有调用负责按序分发队列中的事件.

        public string SessionId { get; } = Guid.NewGuid().ToString("N"); // 当前运行的随机标识, 不包含设备或玩家信息.
        public bool Enabled => this._sinks.Length != 0; // 调用方可据此跳过字段准备和关联 ID 分配.
        internal bool NeedsSnapshots { get; } // 是否需要在选档前后冻结库存和输入.
        internal bool NeedsCandidateDetails { get; } // 完整明细订阅者需要单元、底价、缓存时长等字段.
        internal long LastSequence => Interlocked.Read(ref this._dispatchedSequence); // 重入时仍在排队的事件尚未进入历史.
        internal long UtcNow => this._utcNow(); // 事件与采样共享的 UTC 毫秒读数.

        /// <summary>按注入顺序绑定接收器, 不提供接收器时关闭采集.</summary>
        /// <param name="sinks">接收器列表, 每一项都必须是有效实例.</param>
        public AdTracker(params IAdEventSink[] sinks)
            : this(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sinks)
        {
        }

        /// <summary>绑定与模拟历史一致的时钟, 便于按真实发单边界验证滚动窗口.</summary>
        /// <param name="utcNow">当前 UTC 毫秒提供方.</param>
        /// <param name="sinks">按投递顺序排列的接收器.</param>
        internal AdTracker(Func<long> utcNow, params IAdEventSink[] sinks)
        {
            this._utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
            if (sinks == null)
                throw new ArgumentNullException(nameof(sinks));

            // 复制配置, 防止宿主在分发中途更换数组元素.
            this._sinks = (IAdEventSink[])sinks.Clone();
            if (Array.IndexOf(this._sinks, null) >= 0)
                throw new ArgumentException("事件接收器不能为空.", nameof(sinks));

            // 同时启用调试和远程点位时只采样一次, 各出口自行选择所需字段.
            NeedsCandidateDetails = Array.Exists(this._sinks, sink => sink is IAdDecisionSnapshotSink);
            NeedsSnapshots = NeedsCandidateDetails || Array.Exists(this._sinks, sink =>
                sink is ICompactSnapshotSink compact && compact.NeedsSnapshot);
        }

        /// <summary>正式采用新目标时分配决策标识.</summary>
        /// <returns>可跨加载与展示事件复用的决策 ID.</returns>
        public string NewDecisionId() => NextId("D");

        /// <summary>每次真实发单前分配加载标识, 重试另取新值.</summary>
        /// <returns>本次加载的唯一 ID.</returns>
        public string NewLoadId() => NextId("L");

        /// <summary>收到业务展示请求时分配标识, 包含后续被拦截的请求.</summary>
        /// <returns>本次展示请求的唯一 ID.</returns>
        public string NewShowId() => NextId("S");

        /// <summary>平台或宿主没有现成收益标识时为有效收益分配一次标识.</summary>
        /// <returns>供同一次收益的各输出端复用的 ID.</returns>
        public string NewRevenueId() => NextId("R");

        /// <summary>生成业务关联标识, 不占用事件序号.</summary>
        /// <param name="kind">区分决策、加载、展示和收益的前缀.</param>
        /// <returns>由运行标识、类型与编号组成的字符串.</returns>
        private string NextId(string kind)
        {
            var number = Interlocked.Increment(ref this._requestNumber);
            return SessionId + "-" + kind + number.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>按入队顺序采集事件. 重入或并发调用只入队, 由当前分发线程继续投递.</summary>
        /// <param name="eventType">发生的广告事件.</param>
        /// <param name="format">所属广告格式.</param>
        /// <param name="data">当前业务字段, 未知字段留空.</param>
        public void Track(AdEventType eventType, AdFormat format, AdEventData data = default) =>
            TrackAt(eventType, format, data, null);

        /// <summary>允许已先行完成发单登记的事件复用同一时间, 普通事件在入队时取时钟.</summary>
        /// <param name="eventType">当前生命周期事件.</param>
        /// <param name="format">广告格式.</param>
        /// <param name="data">当前事件的业务数据.</param>
        /// <param name="timestampUtc">登记的发单时刻, 未指定时使用当前 UTC 毫秒.</param>
        internal void TrackAt(AdEventType eventType, AdFormat format, AdEventData data, long? timestampUtc)
        {
            if (!Enabled)
                return;

            // 编号与入队保持同一顺序, 接收器重入时等待原事件完成全部投递.
            lock (this._pending)
            {
                this._pending.Enqueue(new AdEvent(SessionId, ++this._sequence, eventType, format, data, timestampUtc ?? UtcNow));
                if (this._dispatching)
                    return;
                this._dispatching = true;
            }

            // 仅在取出事件时持锁, 不在锁内调用外部代码.
            while (true)
            {
                AdEvent current;
                lock (this._pending)
                {
                    if (this._pending.Count == 0)
                    {
                        this._dispatching = false;
                        return;
                    }
                    current = this._pending.Dequeue();
                    // 统计在外部接收器之前更新. 接收器同步发起下一次决策时, 截止到当前分发的事件.
                    Interlocked.Exchange(ref this._dispatchedSequence, current.Sequence);
                }

                // 同一事件实例投递给所有接收器, 单个输出失败不影响后续接收器或事件.
                foreach (var sink in this._sinks)
                {
                    try
                    {
                        sink.Track(current);
                    }
                    catch (Exception exception)
                    {
                        AdsLog.Warn($"事件投递失败, sink={sink.GetType().Name}, eventId={current.EventId}, 继续分发. {exception}");
                    }
                }
            }
        }
    }
}
