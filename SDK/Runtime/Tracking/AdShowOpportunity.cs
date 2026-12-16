using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Samples;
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
        private AdEventData _data; // 只保存值快照, 不持有可复用的库存引用.

        /// <summary>先记录机会分母, 后续拦截也保留该记录.</summary>
        /// <param name="tracker">共享采集器.</param>
        /// <param name="elapsed">单调时钟.</param>
        /// <param name="format">请求格式.</param>
        /// <param name="placement">业务版位.</param>
        /// <param name="decisionId">请求时决策标识.</param>
        /// <param name="target">请求时目标档.</param>
        /// <param name="sample">占用前的库存和环境快照.</param>
        /// <param name="context">请求时冻结的业务快照.</param>
        internal AdShowOpportunity(AdTracker tracker, Func<TimeSpan> elapsed, AdFormat format,
            string placement, string decisionId, AdTier? target, AdTrainingSample? sample, AdShowContext? context)
        {
            this._tracker = tracker;
            this._elapsed = elapsed;
            this._requested = elapsed();
            this._format = format;
            this._data = new AdEventData
            {
                ShowId = tracker.NewShowId(), Placement = placement, DecisionId = decisionId, TargetTier = target,
                ShowContext = context
            };
            var request = this._data;
            request.Sample = sample;
            tracker.Track(AdEventType.ShowRequested, format, request);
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
            this._data.LoadDecisionId = source?.DecisionId;
            this._data.LoadId = source?.LoadId;
            this._data.AdUnitId = unit;
            this._data.ActualTier = actual;
            if (this._data.TargetTier.HasValue)
                this._data.IsFallback = actual == AdTier.Base && this._data.TargetTier != actual;

            // 展示机会可能使用上一轮库存, 缓存年龄从实际加载完成算起.
            this._data.CacheDurationMs = (long?)(this._elapsed() - source?.LoadedAt)?.TotalMilliseconds;
            this._tracker.Track(AdEventType.InventoryReserved, this._format, this._data);
            this._tracker.Track(AdEventType.ShowSubmitted, this._format, this._data);
        }

        /// <summary>平台确认后才记录展示成功.</summary>
        internal void Display()
        {
            this._displayed = this._elapsed();
            this._data.ShowWaitMs = (long)(this._displayed.Value - this._requested).TotalMilliseconds;
            this._tracker.Track(AdEventType.ShowSucceeded, this._format, this._data);
        }

        /// <summary>记录首次有效奖励.</summary>
        internal void Reward() => this._tracker.Track(AdEventType.RewardReceived, this._format, this._data);

        /// <summary>收益独立成行, 不污染随后到达的奖励或关闭事件.</summary>
        /// <param name="usd">有效美元收益.</param>
        /// <param name="network">渠道.</param>
        /// <param name="precision">平台精度.</param>
        internal void Pay(double usd, string network, string precision)
        {
            var data = this._data;
            data.RevenueId = this._tracker.NewRevenueId();
            data.RevenueUsd = usd;
            data.Network = network;
            data.Precision = precision;
            this._tracker.Track(AdEventType.RevenuePaid, this._format, data);
        }

        /// <summary>结束一次展示, 未确认展示时不伪造展示时长.</summary>
        /// <param name="failure">受控失败分类, 正常关闭为空.</param>
        /// <param name="code">可选平台错误码.</param>
        /// <param name="info">失败时平台返回的渠道与估值.</param>
        internal void End(string failure, int? code, AdPlatformInfo info)
        {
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
