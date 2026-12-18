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
        private AdTier? _secondTier; // 正式采用时冻结的唯一后备梯度, 常规为相邻低档, 上探为提价前的常规档.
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
            this._secondTier = null;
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
            Target = canRequest ? this._secondTier ?? AdTier.Base : AdTier.Base;
            this._secondTier = null;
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
            before = this._events?.Snapshot(format);
            if (before != null)
            {
                before.Context = context;
                before.ModelInput = input;
                before.RecentShows = statistics?.RecentShows.ToArray();
            }
            return input;
        }

        /// <summary>按本轮授权、历史和库存依次评估, 常规轮次跳过上探专用查询.</summary>
        /// <param name="history">预测前的同格式历史.</param>
        /// <param name="summary">本轮价格与候选摘要.</param>
        /// <param name="version">判断宿主回调是否已经启动了下一轮.</param>
        /// <returns>跳过原因或 PriceDecay 表示采用候选.</returns>
        private string AssessProbe(AdStatisticsSnapshot history, AdDecisionSummary summary, int version)
        {
            if (!this._config.CanProbe(summary.DecisionCountry) || version != this._version)
                return "ProbeDisabled";

            // 先用本地历史筛选, 只在确实可能升档时查询平台.
            var reason = AdProbePolicy.Evaluate(this._config, history, ClosedShowId, summary);
            if (reason == null)
                reason = this._checkStock(summary);
            summary.IsProbe = reason == null;
            return reason ?? "PriceDecay";
        }

        /// <summary>校验预测并发布当前轮次的价格与目标.</summary>
        /// <param name="version">发起推理时的轮次.</param>
        /// <returns>本轮预测及采用任务.</returns>
        private async Task SelectAsync(int version)
        {
            var format = this._config.Format;
            var summary = this._events?.BeginDecision();
            AdDecisionSnapshot before = null;
            AdTierModelInput input = null;
            var target = AdTier.Base;
            double? predictedEcpm = null;
            var reason = this._model == null ? "NoModel" : "NoPriceBands";
            var assess = ClosedShowId != null && summary != null && this._checkStock != null && this._config.ProbeConfigured;

            // 启动、展示失败和到期恢复走常规路径. 只有自然关闭的已确认展示能触发规则.
            if ((this._model != null || assess) && this._config.PriceBoundaries != null)
            {
                try
                {
                    input = ReadInput(summary, out var history, out before);
                    if (version != this._version)
                        return;
                    Origin = summary?.FreezeOrigin(null);
                    reason = assess ? AssessProbe(history, summary, version) : "Model";
                    if (version != this._version)
                        return;

                    // 上探直接采用 H, 请求仍记录 C. 其余轮次优先使用注入的常规预测.
                    if (summary?.IsProbe == true && summary.ProbeTier is { } probe)
                    {
                        target = probe;
                        predictedEcpm = summary.ReferenceEcpm;
                    }
                    else if (this._model != null)
                    {
                        var price = await this._model(input);
                        if (price >= 0 && price <= double.MaxValue)
                        {
                            target = this._config.TierFor(price.Value);
                            predictedEcpm = price;
                        }
                        else
                        {
                            reason = "InvalidPrice";
                            AdsLog.Warn($"预测价格无效, format={format}, 使用基准.");
                        }
                    }
                    else if (reason != "ProbeDisabled")
                    {
                        // 首测尚无模型时, 只取刚关闭展示的已结算价格. 待结算时不能跨过这笔取旧价.
                        var latest = history?.Confirmed.FirstOrDefault();
                        if (latest?.ShowId == ClosedShowId && latest?.IsSettled == true && input.LastEcpm is { } price)
                        {
                            predictedEcpm = price;
                            target = this._config.TierFor(price);
                        }
                    }
                    else if (before != null)
                        before.ModelInput = null;
                }
                catch (Exception exception)
                {
                    reason = "PredictionFailed";
                    AdsLog.Warn($"读取输入或预测失败, format={format}, 使用基准. {exception}");
                }
            }

            // 跳过推理或取值失败时仍可记录候选, 只有真正交给模型的输入才会出现在明细中.
            if (input == null && version == this._version)
            {
                before = this._events?.Snapshot(format);
                // 无模型的恢复轮也能读取已登记结果, 保持实际模型输入为空.
                if (summary != null && this._statistics is IAdProbeLedger && reason == "NoModel")
                {
                    var history = this._statistics.Read(format);
                    if (history.Probe.LastStart.HasValue)
                        history.Probe.Describe(history.CapturedUtcMs, summary);
                }
            }

            // 异步等待或明细回调期间可能已用基准完成展示或已退出, 不发布过期结果.
            if (version != this._version)
                return;
            OriginalTarget = Target = target;
            PredictedEcpm = predictedEcpm;

            // 上探从本轮已评估的 N 恢复, 不重新读取宿主或调用模型. P5 以下只有 Base.
            if (summary?.IsProbe == true)
                this._secondTier = summary.NormalTier;
            else if (target > AdTier.Base + 1)
                this._secondTier = target - 1;

            // 上探保留常规档 N 和参考价 C. 常规决策按实际预测值记录, 未取得价格时保留空值.
            if (summary != null && !summary.IsProbe)
            {
                summary.ReferenceEcpm = predictedEcpm;
                summary.NormalTier = predictedEcpm.HasValue ? target : (AdTier?)null;
            }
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
