using System.Globalization;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Tracking.Events
{
    /// <summary>调用方按事件填写的可选字段, 采集时按值复制.</summary>
    public struct AdEventData
    {
        private AdNetworkResponse[] _responses; // 独立副本, 防止任一接收器改写其他接收器的数据.
        private AdDecisionSummary _decisionSummary; // 只在选档事件持有摘要, 避免所有事件按值复制历史字段.
        public AdShowContext? ShowContext { get; set; } // 展示请求时的业务快照.
        public int? ConsecutiveFailures { get; set; } // 同格式同单元连续失败次数, 首败为 1.
        public double? ValueUsd { get; set; } // 加载或展示失败时的估值, 不计入收益.
        public AdNetworkResponse[] Responses
        {
            get => (AdNetworkResponse[])this._responses?.Clone();
            set => this._responses = (AdNetworkResponse[])value?.Clone();
        }

        // 只读快照与可上报的决策摘要分开, 即使没有订阅候选明细也可以记录摘要.
        public AdDecisionSummary DecisionSummary
        {
            get => this._decisionSummary?.Copy();
            set => this._decisionSummary = value?.Copy();
        }

        public AdDecisionSnapshot Adopted { get; set; } // 正式采用时的候选状态.
        public AdDecisionSnapshot PredictionInput { get; set; } // 选档前可见的候选与宿主输入.
        public string SelectionReason { get; set; } // 模型选档或回退原因.
        public double? PredictedEcpm { get; set; } // 本轮输出的美元 eCPM, 未得到有效预测时为空.
        public string DecisionId { get; set; } // 事件发生时所属的决策.
        public string LoadDecisionId { get; set; } // 实际库存加载时的决策.
        public AdDecisionOrigin DecisionOrigin { get; set; } // 作出当前选择时的地区与版本, 展示回调沿用请求时的快照.
        public AdDecisionOrigin LoadOrigin { get; set; } // 真实库存发单时的地区与版本, 可能早于本轮决策.
        public string LoadId { get; set; } // 本次真实加载的标识.
        public string ParentLoadId { get; set; } // 引起本次重试的失败加载标识.
        public string ShowId { get; set; } // 业务展示请求标识, 被拦截时也保留.
        public AdShowSource? ShowSource { get; set; } // 占用库存时确定的展示动作, 提交前为空.
        public string RevenueId { get; set; } // 单笔收益的去重标识, 迟到回调沿用原展示来源.
        public string AdUnitId { get; set; } // 实际广告单元.
        public string Placement { get; set; } // 调用方提供的版位.
        public AdTier? TargetTier { get; set; } // 当时采用的目标档位.
        public AdTier? ActualTier { get; set; } // 实际加载或展示的档位.
        public bool? TargetAvailable { get; set; } // 决策结果确认的目标可用性.
        public bool? IsFirstOpportunity { get; set; } // 本轮首次进入选库存的机会, 尚无决策时为空.
        public bool? TargetReady { get; set; } // 展示选库存时原目标是否就绪, 未检查时为空.
        public bool? BaseReady { get; set; } // 展示选库存时基准是否就绪, 未检查时为空.
        public bool? IsFallback { get; set; } // 本次展示是否使用基准兜底.
        public string FallbackReason { get; set; } // 使用基准兜底时的原因分类.
        public AdLoadReason? LoadReason { get; set; } // 发起加载的原因.
        public int? RetryCount { get; set; } // 连续加载链中的重试次数.
        public long? RetryDelayMs { get; set; } // 本次退避等待毫秒数.
        public long? LoadDurationMs { get; set; } // 从请求到收到加载结果的毫秒数.
        public long? CacheDurationMs { get; set; } // 就绪到占用或过期的毫秒数.
        public long? ShowDurationMs { get; set; } // 确认展示到本次点击或结束的毫秒数.
        public int? ClickIndex { get; set; } // 同一次展示中的点击序号, 仅点击事件有值.
        public long? ShowWaitMs { get; set; } // 业务请求到确认展示、拦截或展示前失败的毫秒数.
        public AdRejectReason? RejectReason { get; set; } // 请求未提交展示的原因.
        public int? ErrorCode { get; set; } // 平台返回的错误码.
        public string ErrorMessage { get; set; } // 供本地诊断使用的脱敏错误说明.
        public double? RevenueUsd { get; set; } // 单次美元收益, 零收益和未收到收益分开记录.
        public double? Ecpm => RevenueUsd * 1000; // 单次收益折算的千次展示美元收入.
        public string Network { get; set; } // 实际广告渠道.
        public string Precision { get; set; } // 平台收益精度.
    }

    /// <summary>采集时固定的事件快照, 允许接收器留存供后续异步写入.</summary>
    public sealed class AdEvent
    {
        public const int SchemaVersion = 1; // 本地调试 JSONL 的首版明细协议.
        public string SessionId { get; } // 采集器所代表的运行周期.
        public string EventId { get; } // 本条事件在所有输出端共用的标识.
        public long Sequence { get; } // 运行周期内从 1 开始的事件序号.
        public long TimestampUtc { get; } // UTC Unix 毫秒, 提前到账的收益保留原始回调时间.
        public AdEventType EventType { get; } // 本次记录的生命周期事件.
        public AdFormat Format { get; } // 事件所属的广告格式.
        public AdEventData Data { get; } // 按值返回的业务字段副本.

        /// <summary>在分发前固定时间、事件身份和业务字段.</summary>
        /// <param name="sessionId">采集器运行标识.</param>
        /// <param name="sequence">本次运行内的事件序号.</param>
        /// <param name="eventType">业务事件类型.</param>
        /// <param name="format">事件所属的广告格式.</param>
        /// <param name="data">调用方在事件发生时提供的字段.</param>
        /// <param name="timestampUtc">事件发生时的 UTC 毫秒, 处理先后按序号判断.</param>
        internal AdEvent(string sessionId, long sequence, AdEventType eventType, AdFormat format, AdEventData data, long timestampUtc)
        {
            // 序号决定同毫秒事件的先后顺序, 时钟调整不改变事件身份.
            SessionId = sessionId;
            Sequence = sequence;
            EventId = sessionId + "-E" + sequence.ToString(CultureInfo.InvariantCulture);
            TimestampUtc = timestampUtc;

            // 固定调用时的业务数据, 避免后续换档或库存复用改变原事件.
            EventType = eventType;
            Format = format;
            Data = data;
        }
    }
}
