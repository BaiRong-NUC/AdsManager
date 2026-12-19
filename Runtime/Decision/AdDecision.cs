using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Decision.Probing;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Decision.Features;

namespace LSFramework.Ads.Decision
{
    /// <summary>每轮只预测一次价格, 按该格式的区间选择目标.</summary>
    internal sealed class AdDecision
    {
        private readonly AdUnitConfig _config; // 本格式的价格分界和单元映射.
        private readonly AdTierModel _model; // 可选的本地价格预测函数.
        private readonly IAdStatisticsReader _statistics; // 在推理前读取同格式历史.
        private readonly Func<AdModelContext> _context; // 模型独立读取宿主输入.
        private readonly AdLifecycleEvents _events; // 可选的决策采集入口.
        private readonly Action _changed; // 采用新目标后通知流程层备货.
        private readonly Func<AdDecisionSummary, string> _checkStock; // 由流程层复核基准及两个候选, 返回跳过原因.
        private int _version; // 防止旧任务覆盖新一轮或退出后的状态.
        internal AdTier? BackupTier { get; private set; } // 常规为相邻低档, 上探为预测时冻结的 N, 第一次明确失败后消耗.
        internal AdTier? OriginalTarget { get; private set; } // 本轮首次选档, 退档后仍用于归因.
        internal AdTier? Target { get; private set; } // 当前备货档位, 等待预测时为空.
        internal string TargetId => Target.HasValue ? this._config.UnitId(Target.Value) : null; // 当前备货单元.
        internal double? PredictedEcpm { get; private set; } // 同一轮退档保留原始预测价.
        internal AdDecisionOrigin Origin { get; private set; } // 当前轮次的来源, 预测完成前没有正式决策 ID.
        internal string ClosedShowId { get; private set; } // 触发本轮决策的确认展示, 启动或恢复时为空.

        /// <summary>绑定预测所需的只读输入与结果出口.</summary>
        /// <param name="config">本格式已校验的价格和单元配置.</param>
        /// <param name="model">价格预测入口.</param>
        /// <param name="statistics">本地统计读取器.</param>
        /// <param name="context">设备和玩家输入来源.</param>
        /// <param name="events">采集入口.</param>
        /// <param name="changed">目标采用通知.</param>
        /// <param name="checkStock">仅在历史与额度符合条件时调用的库存复核入口.</param>
        internal AdDecision(AdUnitConfig config, AdTierModel model, IAdStatisticsReader statistics,
            Func<AdModelContext> context, AdLifecycleEvents events, Action changed, Func<AdDecisionSummary, string> checkStock)
        {
            this._config = config;
            this._model = model;
            this._statistics = statistics;
            this._context = context;
            this._events = events;
            this._changed = changed;
            this._checkStock = checkStock;
        }

        /// <summary>启动、正常关闭或结束未消费的上探时重新取值, 不等待上轮库存结果.</summary>
        /// <param name="closedShowId">刚确认且正常关闭的展示标识, 其他入口不允许触发上探.</param>
        internal void Advance(string closedShowId = null)
        {
            ClosedShowId = closedShowId;
            OriginalTarget = Target = null;
            BackupTier = null;
            PredictedEcpm = null;
            Origin = null;
            _ = SelectAsync(++this._version);
        }

        /// <summary>首档失败时消耗唯一的后备梯度, 后备失败或剩余额度不足时只保留基准.</summary>
        /// <param name="failed">真实失败的档位.</param>
        /// <param name="canRequest">本轮是否仍有梯度请求额度.</param>
        /// <returns>是否已切换到后备梯度或基准.</returns>
        internal bool TryLower(AdTier failed, bool canRequest)
        {
            if (Target != failed || failed == AdTier.Base)
                return false;

            // 先消费后备档再通知库存. 即使后备单元同步失败, 也不会继续向下查找第三档.
            Target = canRequest ? BackupTier ?? AdTier.Base : AdTier.Base;
            BackupTier = null;
            return true;
        }

        /// <summary>退出后使在途预测失效.</summary>
        internal void Stop() => this._version++;

        /// <summary>读取一次宿主和同格式历史, 在调用模型或复核库存之前冻结真实输入.</summary>
        /// <param name="summary">本轮选档开始时已有的标量, 关闭采集时为空.</param>
        /// <param name="statistics">与模型输入同一时点的历史.</param>
        /// <param name="before">按订阅生成的预测前快照.</param>
        /// <returns>供规则与常规模型共用的只读特征.</returns>
        private AdTierModelInput ReadInput(AdDecisionSummary summary, out AdStatisticsSnapshot statistics,
            out AdDecisionSnapshot before)
        {
            // 地区只从宿主读取一次. 本地统计读错格式时拒绝跨格式使用历史.
            var format = this._config.Format;
            var context = this._context?.Invoke() ?? default;
            context.Normalize();
            if (summary != null)
                summary.DecisionCountry = context.Country;
            statistics = this._statistics?.Read(format);
            if (statistics != null && statistics.Format != format)
                throw new InvalidOperationException("统计格式与请求不一致.");

            // 上探结束后的恢复决策也要携带上一轮结果, 让失败或到期能够与下一轮常规请求对照.
            if (summary != null && statistics?.Probe.LastStart != null)
                statistics.Probe.Describe(statistics.CapturedUtcMs, summary);

            // 快照仅记录实际用于选档的输入, 异步等待期间不重算价格和展示序列.
            var input = new AdTierModelInput(format, context, statistics);
            // 末次展示待结算时 LastEcpm 可能是之前的一笔. 决策摘要的 C 必须对应最新确认展示本身.
            if (summary != null && statistics?.Confirmed.Count > 0)
                summary.LatestEcpm = statistics.Confirmed[0].Ecpm;
            before = this._events?.Snapshot(format);
            if (before != null)
            {
                before.Context = context;
                before.ModelInput = input;
                before.RecentShows = statistics?.RecentShows.ToArray();
            }
            return input;
        }

        /// <summary>常规档已确定后按授权、实收历史和库存评估上探, 不再调用模型.</summary>
        /// <param name="history">预测前的同格式历史.</param>
        /// <param name="summary">本轮价格与候选摘要.</param>
        /// <param name="version">判断宿主回调是否已经启动了下一轮.</param>
        /// <returns>跳过原因或 PriceDecay 表示采用候选.</returns>
        private string AssessProbe(AdStatisticsSnapshot history, AdDecisionSummary summary, int version)
        {
            if (!this._config.CanProbe(summary.DecisionCountry) || version != this._version)
                return "ProbeDisabled";

            try
            {
                // 模型可能异步返回. 用当前时间复核窗口, 三笔价格和频控记录只取预测前冻结的历史.
                var reason = AdProbePolicy.Evaluate(this._config, history, ClosedShowId, summary, this._events.UtcNow);
                if (reason == null && version == this._version)
                    reason = this._checkStock(summary);
                summary.IsProbe = reason == null && version == this._version;
                return reason ?? "PriceDecay";
            }
            catch (Exception exception)
            {
                // 上探是附加动作. 已有正常预测时, 复核异常只撤销此次上探资格.
                AdsLog.Warn($"上探复核失败, format={this._config.Format}, 沿用已冻结常规档. {exception}");
                return "ProbeCheckFailed";
            }
        }

        /// <summary>区分可用预测、冷启动、待结算和异常结果. 仅有效预测允许继续评估主动上探.</summary>
        /// <param name="input">模型实际收到的冻结输入.</param>
        /// <param name="price">本轮唯一一次模型调用的返回值.</param>
        /// <param name="reason">常规选档或价格不可用的原因.</param>
        /// <returns>有效的美元 eCPM, 含真实零价.</returns>
        private static double? ValidatePrice(AdTierModelInput input, double? price, out string reason)
        {
            if (price >= 0 && price <= double.MaxValue)
            {
                reason = "Model";
                return price;
            }

            // 缺少已结算历史是预期状态. 非法模型结果则记录格式, 后续尝试按末价备货.
            if (!price.HasValue && input.LatestPending)
                reason = "PendingRevenue";
            else if (!price.HasValue && !input.LastEcpm.HasValue)
                reason = "NoHistory";
            else
            {
                reason = "InvalidPrice";
                AdsLog.Warn($"预测价格无效, format={input.Format}, 检查本轮已结算末价.");
            }
            return null;
        }

        /// <summary>先预测再冻结常规档, 仅在 H 高于 N 且复核通过时改用上探档.</summary>
        /// <param name="version">发起推理时的轮次.</param>
        /// <returns>本轮预测及采用任务.</returns>
        private async Task SelectAsync(int version)
        {
            var format = this._config.Format;
            var summary = this._events?.BeginDecision();
            AdDecisionSnapshot before = null;
            AdTierModelInput input = null;
            AdStatisticsSnapshot history = null;
            double? predictedEcpm = null;
            var reason = this._config.PriceBoundaries == null ? "NoPriceBands" : "NoModel";

            // 所有轮次共用一次输入读取和一次预测. 等待期间只发布未决来源, 允许已有库存或 Base 垫播.
            if ((this._model != null || this._statistics != null) && this._config.PriceBoundaries != null)
            {
                try
                {
                    input = ReadInput(summary, out history, out before);
                    if (version != this._version)
                        return;
                    Origin = summary?.FreezeOrigin(null);
                    if (this._model != null)
                    {
                        var price = await this._model(input);
                        if (version != this._version)
                            return;
                        predictedEcpm = ValidatePrice(input, price, out reason);
                    }
                    else if (input.LatestPending)
                        reason = "PendingRevenue";
                }
                catch (Exception exception)
                {
                    reason = "PredictionFailed";
                    AdsLog.Warn($"读取输入或预测失败, format={format}, 有冻结末价时按末价选档, 否则使用基准. {exception}");
                }
            }

            // 优先按 P 查档一次. 预测缺失、异常时只允许按冻结末价或 Base 常规备货.
            if (version != this._version)
                return;
            var reference = predictedEcpm ?? input?.LastEcpm;
            var normal = AdTier.Base;
            if (reference >= 0 && reference <= double.MaxValue)
            {
                normal = this._config.TierFor(reference.Value);
                if (summary != null)
                {
                    summary.ReferenceEcpm = reference;
                    summary.NormalTier = normal;
                }
            }

            // 只有确认展示自然关闭后才允许尝试 H. 频控或库存未通过时继续使用已冻结的 N.
            var target = normal;
            if (predictedEcpm.HasValue && ClosedShowId != null && summary != null && this._checkStock != null &&
                this._config.ProbeConfigured)
            {
                reason = AssessProbe(history, summary, version);
                if (summary.IsProbe && summary.ProbeTier is { } higher)
                    target = higher;
            }

            // 跳过推理或取值失败时仍可记录候选. 本轮没有有效输入时不合成历史.
            if (input == null)
                before = this._events?.Snapshot(format);

            // 异步等待或明细回调期间可能已用基准完成展示或已退出, 不发布过期结果.
            if (version != this._version)
                return;
            OriginalTarget = Target = target;
            PredictedEcpm = predictedEcpm;

            // 上探从本轮已评估的 N 恢复, 不重新读取宿主或调用模型. P5 以下只有 Base.
            if (summary?.IsProbe == true)
                BackupTier = normal;
            else if (normal > AdTier.Base + 1)
                BackupTier = normal - 1;

            Origin = summary?.FreezeOrigin(this._events.NewDecisionId());
            this._events?.Decision(
                format,
                Origin,
                target,
                prediction: before,
                predictedEcpm: PredictedEcpm,
                reason: reason,
                summary: summary);
            if (version == this._version)
                this._changed();
        }
    }
}
