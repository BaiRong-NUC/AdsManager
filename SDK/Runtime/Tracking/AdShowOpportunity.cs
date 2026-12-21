using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Flow.Show;

namespace LSFramework.Ads.Tracking
{
    /// <summary>固定一次业务机会的关联信息, 关闭后仍可接收原会话的迟到收益.</summary>
    internal sealed class AdShowOpportunity
    {
        private readonly AdTracker _tracker; // 与加载事件共用的分发器.
        private readonly Func<TimeSpan> _elapsed; // 缓存和等待耗时使用同一时钟.
        private readonly AdFormat _format; // 请求的广告格式.
        private readonly TimeSpan _requested; // 进入全屏互斥检查前的时间.
        private TimeSpan? _displayed; // 平台确认展示的时间.
        private int _clickIndex; // 此次确认展示内的点击次数, 换库存或换轮均不复用.
        private (double Usd, string Network, string Precision, long ReceivedUtcMs)? _pendingRevenue; // 提前到账的首笔收益和原始时间.
        private AdEventData _data; // 只保存值快照, 不持有可复用的库存引用.
        internal string ShowId => this._data.ShowId; // 正常关闭时核对最后一笔确认展示的标识.

        /// <summary>先记录机会分母, 后续拦截也保留该记录.</summary>
        /// <param name="tracker">共享采集器.</param>
        /// <param name="elapsed">单调时钟.</param>
        /// <param name="format">请求格式.</param>
        /// <param name="placement">业务版位.</param>
        /// <param name="origin">请求时地区、版本和决策标识.</param>
        /// <param name="target">请求时目标档.</param>
        /// <param name="context">请求时冻结的业务快照.</param>
        internal AdShowOpportunity(AdTracker tracker, Func<TimeSpan> elapsed, AdFormat format,
            string placement, AdDecisionOrigin origin, AdTier? target, AdShowContext? context)
        {
            this._tracker = tracker;
            this._elapsed = elapsed;
            this._requested = elapsed();
            this._format = format;
            this._data = new AdEventData
            {
                ShowId = tracker.NewShowId(),
                Placement = placement,
                DecisionId = origin?.Id,
                DecisionOrigin = origin,
                TargetTier = target,
                ShowContext = context
            };
            tracker.Track(AdEventType.ShowRequested, format, this._data);
        }

        /// <summary>记录本次实际选库存的事实, 仅供后续拦截、提交和回调使用.</summary>
        /// <param name="first">本轮首次进入库存选择, 未采用决策时为空.</param>
        /// <param name="targetReady">原目标复核结果.</param>
        /// <param name="baseReady">基准复核结果.</param>
        /// <param name="fallbackReason">梯度不可用或基准估值更高时采用基准的原因.</param>
        internal void RecordSelection(bool? first, bool? targetReady, bool? baseReady, string fallbackReason)
        {
            this._data.IsFirstOpportunity = first;
            this._data.TargetReady = targetReady;
            this._data.BaseReady = baseReady;
            this._data.FallbackReason = fallbackReason;
        }

        /// <summary>只记录拦截原因, 不计入平台展示提交数.</summary>
        /// <param name="reason">未提交原因.</param>
        internal void Reject(AdRejectReason reason)
        {
            this._data.RejectReason = reason;
            this._data.ShowWaitMs = (long)(this._elapsed() - this._requested).TotalMilliseconds;
            this._tracker.Track(AdEventType.ShowRejected, this._format, this._data);
        }

        /// <summary>在调用平台前固定已占用库存的原始来源.</summary>
        /// <param name="source">原始请求, 手动准备的库存允许为空.</param>
        /// <param name="unit">实际提交单元.</param>
        /// <param name="actual">实际提交档位.</param>
        internal void Submit(AdLoadContext source, string unit, AdTier actual)
        {
            this._data.LoadDecisionId = source?.Origin?.Id;
            this._data.LoadOrigin = source?.Origin;
            this._data.LoadId = source?.LoadId;
            this._data.AdUnitId = unit;
            this._data.ActualTier = actual;
            this._data.ShowSource = ResolveSource(actual);
            if (this._data.TargetTier.HasValue)
                this._data.IsFallback = actual == AdTier.Base && this._data.TargetTier != actual;

            // 展示机会可能使用上一轮库存, 缓存年龄从实际加载完成算起.
            this._data.CacheDurationMs = (long?)(this._elapsed() - source?.LoadedAt)?.TotalMilliseconds;
            this._tracker.Track(AdEventType.ShowSubmitted, this._format, this._data);
        }

        /// <summary>基准兜底按展示轮次记录, 常规轮复用旧上探梯度时保留库存动作.</summary>
        /// <param name="actual">实际占用的档位.</param>
        /// <returns>供同格式历史区分普通展示和上探影响的动作.</returns>
        private AdShowSource ResolveSource(AdTier actual)
        {
            var probe = this._data.DecisionOrigin?.IsProbe == true;
            if (actual == AdTier.Base)
                return probe ? AdShowSource.ProbeFallback : AdShowSource.Base;
            if (this._data.LoadOrigin?.IsProbe == true && this._data.LoadDecisionId != this._data.DecisionId)
                return AdShowSource.ReusedProbe;
            // 本轮恢复到原常规档的展示单独记录, 避免误算成高档命中或下一轮普通样本.
            if (!probe)
                return AdShowSource.Normal;
            return actual == this._data.TargetTier ? AdShowSource.Probe : AdShowSource.ProbeNormal;
        }

        /// <summary>平台确认后才记录展示成功.</summary>
        internal void Display()
        {
            // 先取走早到的收益. 展示事件接收器可能同步关闭当前会话, 已确认的收入仍须按原机会结算.
            var pending = this._pendingRevenue;
            this._pendingRevenue = null;
            this._displayed = this._elapsed();
            this._data.ShowWaitMs = (long)(this._displayed.Value - this._requested).TotalMilliseconds;
            this._tracker.Track(AdEventType.ShowSucceeded, this._format, this._data);

            // 统计先建立确认展示序号, 各出口随后收到同一笔原始回调的结算记录.
            if (pending is { } revenue)
                RecordRevenue(revenue);
        }

        /// <summary>记录每次有效点击与距实际展示的时长, 沿用原始展示和加载标识.</summary>
        internal void Click()
        {
            // 仅在事件副本中填写点击字段. 随后的收益、关闭事件继续使用独立的原始快照.
            var data = this._data;
            data.ClickIndex = ++this._clickIndex;
            data.ShowDurationMs = (long?)(this._elapsed() - this._displayed)?.TotalMilliseconds;
            this._tracker.Track(AdEventType.ShowClicked, this._format, data);
        }

        /// <summary>记录首次有效奖励.</summary>
        internal void Reward() => this._tracker.Track(AdEventType.RewardReceived, this._format, this._data);

        /// <summary>收益独立成行, 不污染随后到达的奖励或关闭事件.</summary>
        /// <param name="usd">有效美元收益.</param>
        /// <param name="network">渠道.</param>
        /// <param name="precision">平台精度.</param>
        /// <param name="receivedUtcMs">平台暂存时的原始到账时间, 未暂存时读取当前采集时钟.</param>
        internal void Pay(double usd, string network, string precision, long? receivedUtcMs = null)
        {
            // 收益可能先于确认回调. 在原机会中暂存, 避免未展示就失败的机会产生远程收入.
            var revenue = (usd, network, precision, receivedUtcMs ?? this._tracker.UtcNow);
            if (!this._displayed.HasValue)
            {
                this._pendingRevenue = revenue;
                return;
            }
            RecordRevenue(revenue);
        }

        /// <summary>确认展示与有效收入都已到达时分配一次收益标识, 沿用实际回调时间.</summary>
        /// <param name="revenue">单次美元实收、渠道、精度和回调到达时的 UTC 毫秒.</param>
        private void RecordRevenue((double Usd, string Network, string Precision, long ReceivedUtcMs) revenue)
        {
            var data = this._data;
            data.RevenueId = this._tracker.NewRevenueId();
            data.RevenueUsd = revenue.Usd;
            data.Network = revenue.Network;
            data.Precision = revenue.Precision;
            this._tracker.TrackAt(AdEventType.RevenuePaid, this._format, data, revenue.ReceivedUtcMs);
        }

        /// <summary>结束一次展示, 未确认展示时不伪造展示时长.</summary>
        /// <param name="failure">受控失败分类, 正常关闭为空.</param>
        /// <param name="code">可选平台错误码.</param>
        /// <param name="info">失败时平台返回的渠道与估值.</param>
        internal void End(string failure, int? code, AdPlatformInfo info)
        {
            // 未确认就关闭或失败时丢弃暂存收入, 已确认的机会仍可在结束后接收原会话的迟到收益.
            this._pendingRevenue = null;
            var data = this._data;
            var now = this._elapsed();
            data.ShowWaitMs ??= (long)(now - this._requested).TotalMilliseconds;
            data.ShowDurationMs = (long?)(now - this._displayed)?.TotalMilliseconds;
            data.ErrorCode = code;
            data.ErrorMessage = failure;
            if (failure != null)
                AdLifecycleEvents.ApplyValue(ref data, info);
            this._tracker.Track(failure == null ? AdEventType.ShowClosed : AdEventType.ShowFailed, this._format, data);
        }
    }
}
