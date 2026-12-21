using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Tracking
{
    /// <summary>统一转换决策和库存事件, 不读取可变库存或参与业务决策.</summary>
    internal sealed class AdLifecycleEvents : IAdDecisionEvents
    {
        private readonly AdTracker _tracker; // 同一管理器内各格式共享的采集器.
        public long UtcNow => this._tracker.UtcNow; // 发单与决策共用的 UTC 毫秒时钟.
        private readonly Func<TimeSpan> _elapsed; // 与预加载器共用的单调时间来源.
        internal Func<AdFormat, TimeSpan, AdDecisionSnapshot> Capture { private get; set; } // 仅决策明细需要遍历库存.
        internal AdTrackingOptions StrategyOptions { private get; set; } // 广告点位的版本来源, 与完整候选订阅独立.
        internal string LocalModelVersion { private get; set; } // 已加载文件的版本, 优先于宿主自定义模型标签.

        /// <summary>在读取模型输入之前记录时间和版本, 避免异步预测完成时才取值.</summary>
        /// <returns>本轮的标量摘要, 是否投递由初始化时绑定的接收器决定.</returns>
        public AdDecisionSummary BeginDecision()
        {
            // 每轮只读取已提供的标量配置, 国家由本轮唯一一次宿主读取补充.
            return new AdDecisionSummary
            {
                DecisionTimeMs = this._tracker.UtcNow,
                DecisionCountry = "UNKNOWN",
                ConfigVersion = StrategyOptions?.ConfigVersion,
                ModelVersion = LocalModelVersion ?? StrategyOptions?.ModelVersion,
                PolicyVersion = StrategyOptions?.PolicyVersion
            };
        }

        /// <summary>在指定业务时刻读取当时可见的特征.</summary>
        /// <param name="format">广告格式.</param>
        /// <returns>没有宿主采样入口时为空.</returns>
        public AdDecisionSnapshot Snapshot(AdFormat format) => Capture?.Invoke(format, this._elapsed());

        /// <summary>绑定已启用的采集器和耗时计算所用的时钟.</summary>
        /// <param name="tracker">事件编号与分发入口.</param>
        /// <param name="elapsed">当前运行内的时间读数.</param>
        internal AdLifecycleEvents(AdTracker tracker, Func<TimeSpan> elapsed)
        {
            this._tracker = tracker;
            this._elapsed = elapsed;
        }

        /// <summary>仅在正式采用候选时分配编号.</summary>
        /// <returns>本轮的决策标识.</returns>
        public string NewDecisionId() => this._tracker.NewDecisionId();

        /// <summary>仅在取得加载权后分配编号.</summary>
        /// <returns>本次请求的加载标识.</returns>
        internal string NewLoadId() => this._tracker.NewLoadId();

        /// <summary>为每次业务请求绑定独立的展示机会.</summary>
        /// <param name="format">请求格式.</param>
        /// <param name="placement">业务版位.</param>
        /// <param name="origin">请求时的决策来源.</param>
        /// <param name="target">当前目标.</param>
        /// <param name="context">请求时的业务快照.</param>
        /// <returns>本次机会的事件入口.</returns>
        internal AdShowOpportunity Request(AdFormat format, string placement, AdDecisionOrigin origin = null,
            AdTier? target = null, AdShowContext? context = null)
        {
            return new AdShowOpportunity(this._tracker, this._elapsed, format, placement, origin, target, context);
        }

        /// <summary>无法唯一归属的收益仅供核对, 不分配展示标识.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="unit">回调单元.</param>
        /// <param name="usd">美元收入.</param>
        /// <param name="network">渠道.</param>
        /// <param name="precision">收入精度.</param>
        internal void Unmatched(AdFormat format, string unit, double usd, string network, string precision)
        {
            this._tracker.Track(AdEventType.RevenueUnmatched, format, new AdEventData
            {
                AdUnitId = unit, RevenueUsd = usd, Network = network, Precision = precision,
                RevenueId = this._tracker.NewRevenueId()
            });
        }

        /// <inheritdoc />
        public void Selected(AdFormat format, AdDecisionOrigin origin, AdTier target, AdDecisionSnapshot prediction,
            double? predictedEcpm, string reason, AdDecisionSummary summary)
        {
            // 正式采用时仅冻结决策, 实际加载和可用性仍由库存及流程单独报告.
            Decision(format, origin, target, prediction: prediction, predictedEcpm: predictedEcpm, reason: reason, summary: summary);
        }

        /// <summary>记录正式决策或它的有效结果, 允许跨轮复用旧库存.</summary>
        /// <param name="format">决策所属格式.</param>
        /// <param name="origin">本轮正式决策的不可变来源.</param>
        /// <param name="target">该轮目标.</param>
        /// <param name="available">实际目标可用性, 正式采用时为空.</param>
        /// <param name="source">确定结果的加载或库存来源, 无真实请求时为空.</param>
        /// <param name="prediction">预测前冻结的样本.</param>
        /// <param name="predictedEcpm">预测输出, 单位为美元每千次展示.</param>
        /// <param name="reason">选档或回退原因.</param>
        /// <param name="summary">本轮正式选档的标量摘要, 仅确认库存状态时为空.</param>
        internal void Decision(AdFormat format, AdDecisionOrigin origin, AdTier target, bool? available = null,
            AdLoadContext source = null, AdDecisionSnapshot prediction = null, double? predictedEcpm = null,
            string reason = null, AdDecisionSummary summary = null)
        {
            // 当前决策与库存来源分开保存, 禁止把旧库存重新归入本轮加载.
            var data = source == null ? default : FromLoad(source);
            data.DecisionId = origin?.Id;
            data.DecisionOrigin = origin;
            data.TargetTier = target;
            data.TargetAvailable = available;
            if (!available.HasValue)
            {
                data.DecisionSummary = summary;
                data.PredictionInput = prediction;
                data.PredictedEcpm = predictedEcpm;
                data.SelectionReason = reason;
                data.Adopted = Snapshot(format);
            }
            var type = available.HasValue ? AdEventType.DecisionResolved : AdEventType.DecisionSelected;
            this._tracker.Track(type, format, data);
        }

        /// <summary>在平台可能同步返回结果之前记录请求.</summary>
        /// <param name="source">已绑定的真实加载.</param>
        /// <param name="timestampUtc">已登记的梯度发单时刻, 基准和单独按 ID 请求时使用入队时间.</param>
        internal void LoadRequested(AdLoadContext source, long? timestampUtc)
        {
            var data = FromLoad(source);
            this._tracker.TrackAt(AdEventType.LoadRequested, source.Format, data, timestampUtc);
        }

        /// <summary>按首次有效结果计算耗时, 错误详情只使用受控分类.</summary>
        /// <param name="result">真实终态, 原始失败说明不进入事件.</param>
        /// <param name="failures">该单元最近一次成功后的连续失败次数.</param>
        internal void LoadCompleted(AdLoadResult result, int failures)
        {
            var data = FromLoad(result.Source);
            data.LoadDurationMs = (long)result.Duration.TotalMilliseconds;
            data.ErrorCode = result.ErrorCode;

            // 只传固定分类, 避免平台错误文本混入分析数据.
            data.Responses = result.Info.Responses;
            if (result.Success)
                ApplyValue(ref data, result.Info);
            else
            {
                // 异常堆栈及平台原始错误不进入本地或远程事件.
                data.ConsecutiveFailures = failures;
                data.ErrorMessage = result.Threw ? "LoadException" : SafeReason(result.Reason,
                    result.CanRetry ? "PlatformFailure" : "InvalidConfiguration");
            }
            var type = result.Success ? AdEventType.LoadSucceeded : AdEventType.LoadFailed;
            this._tracker.Track(type, result.Source.Format, data);
        }

        /// <summary>记录失败请求实际登记或取消的退避任务.</summary>
        /// <param name="source">触发退避的失败请求.</param>
        /// <param name="delay">成功登记的等待时长, 取消时为空.</param>
        internal void RetryChanged(AdLoadContext source, TimeSpan? delay)
        {
            var data = FromLoad(source);
            data.RetryDelayMs = (long?)delay?.TotalMilliseconds;
            var type = delay.HasValue ? AdEventType.LoadRetryScheduled : AdEventType.LoadRetryCancelled;
            this._tracker.Track(type, source.Format, data);
        }

        /// <summary>记录平台确认失效的原库存及其缓存时长.</summary>
        /// <param name="source">失效前的库存快照.</param>
        /// <param name="origin">发现失效时的决策来源.</param>
        /// <param name="target">发现失效时的目标档位.</param>
        internal void InventoryExpired(AdLoadContext source, AdDecisionOrigin origin, AdTier? target)
        {
            var data = FromLoad(source);
            data.DecisionId = origin?.Id;
            data.DecisionOrigin = origin;
            data.TargetTier = target;
            data.CacheDurationMs = (long?)(this._elapsed() - source.LoadedAt)?.TotalMilliseconds;
            this._tracker.Track(AdEventType.InventoryExpired, source.Format, data);
        }

        /// <summary>把一次加载的不可变来源转换为事件公共字段.</summary>
        /// <param name="source">发单时已固定的关联信息.</param>
        /// <returns>供各类事件补充结果字段的数据副本.</returns>
        private static AdEventData FromLoad(AdLoadContext source)
        {
            return new AdEventData
            {
                DecisionId = source.Origin?.Id,
                LoadDecisionId = source.Origin?.Id,
                DecisionOrigin = source.Origin,
                LoadOrigin = source.Origin,
                LoadId = source.LoadId,
                ParentLoadId = source.ParentLoadId,
                AdUnitId = source.AdUnitId,
                ActualTier = source.ActualTier,
                TargetTier = source.TargetTier,
                PredictedEcpm = source.PredictedEcpm,
                LoadReason = source.LoadReason,
                RetryCount = source.RetryCount
            };
        }

        /// <summary>仅保留已知错误语义, 避免原文里的地址、令牌或用户标识进入事件.</summary>
        /// <param name="message">平台回调的原始说明.</param>
        /// <param name="fallback">无法识别时的安全分类.</param>
        /// <returns>允许发送的错误短语.</returns>
        internal static string SafeReason(string message, string fallback)
        {
            if (string.IsNullOrWhiteSpace(message))
                return fallback;
            foreach (var phrase in SafePhrases)
            {
                if (message.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0)
                    return phrase;
            }
            return fallback;
        }

        private static readonly string[] SafePhrases = { "All attempted networks failed", "no fill", "no ads available", "invalid ad unit", "not ready",
            "network error", "timed out", "timeout", "no internet", "already showing", "expired" }; // 允许保留的错误短语.

        /// <summary>记录平台可见的单次广告价值, 与实际展示收益分开.</summary>
        /// <param name="data">正在生成的事件.</param>
        /// <param name="info">平台回调提供的估值和来源.</param>
        internal static void ApplyValue(ref AdEventData data, AdPlatformInfo info)
        {
            data.Network = info.Network;
            data.Precision = info.Precision;
            data.ValueUsd = info.ValidValueUsd;
        }
    }
}
