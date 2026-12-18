using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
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
        private int _version; // 防止旧任务覆盖新一轮或退出后的状态.
        internal AdTier? OriginalTarget { get; private set; } // 本轮首次选档, 退档后仍用于归因.
        internal AdTier? Target { get; private set; } // 当前备货档位, 等待预测时为空.
        internal string TargetId => Target.HasValue ? this._config.UnitId(Target.Value) : null; // 当前备货单元.
        internal double? PredictedEcpm { get; private set; } // 同一轮退档保留原始预测价.
        internal AdDecisionOrigin Origin { get; private set; } // 当前轮次的来源, 预测完成前没有正式决策 ID.

        /// <summary>绑定预测所需的只读输入与结果出口.</summary>
        /// <param name="config">本格式已校验的价格和单元配置.</param>
        /// <param name="model">价格预测入口.</param>
        /// <param name="statistics">本地统计读取器.</param>
        /// <param name="context">设备和玩家输入来源.</param>
        /// <param name="events">采集入口.</param>
        /// <param name="changed">目标采用通知.</param>
        internal AdDecision(AdUnitConfig config, AdTierModel model, IAdStatisticsReader statistics,
            Func<AdModelContext> context, AdLifecycleEvents events, Action changed)
        {
            this._config = config;
            this._model = model;
            this._statistics = statistics;
            this._context = context;
            this._events = events;
            this._changed = changed;
        }

        /// <summary>首轮或正常关闭后重新取值, 不等待上轮库存结果.</summary>
        internal void Advance()
        {
            OriginalTarget = Target = null;
            PredictedEcpm = null;
            Origin = null;
            _ = SelectAsync(++this._version);
        }

        /// <summary>只对当前价格梯度退一档, 基准失败不再降档.</summary>
        /// <param name="failed">真实失败的档位.</param>
        /// <returns>是否已采用更低的备货档位.</returns>
        internal bool TryLower(AdTier failed)
        {
            if (Target != failed || failed == AdTier.Base)
                return false;
            Target = failed - 1;
            return true;
        }

        /// <summary>退出后使在途预测失效.</summary>
        internal void Stop() => this._version++;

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

            // 没有有效分界配置时保留基准, 避免猜测价格或目标.
            if (this._model != null && this._config.PriceBoundaries != null)
            {
                try
                {
                    // 宿主只读一次, 明细只接收副本, 不向模型提供数据.
                    var context = this._context?.Invoke() ?? default;
                    context.Normalize();
                    if (summary != null)
                        summary.DecisionCountry = context.Country;
                    var statistics = this._statistics?.Read(format);
                    if (statistics != null && statistics.Format != format)
                        throw new InvalidOperationException("统计格式与请求不一致.");
                    input = new AdTierModelInput(format, context, statistics);

                    // 所有输入就绪后再冻结截止序号. 模型和明细共享同一份只读输入, 异步等待期间不重算历史.
                    before = this._events?.Snapshot(format);
                    if (before != null)
                    {
                        before.Context = context;
                        before.ModelInput = input;
                        before.RecentShows = statistics?.RecentShows.ToArray();
                    }
                    // 宿主或底价查询可能重入流程. 已过期时不能覆盖新一轮的备货来源.
                    if (version != this._version)
                        return;
                    Origin = summary?.FreezeOrigin(null);
                    var price = await this._model(input);

                    // 价格恰好命中分界时进入高一档, 第一个梯度从编号 2 开始.
                    if (price >= 0 && price <= double.MaxValue)
                    {
                        target = AdTier.Base + 1;
                        foreach (var boundary in this._config.PriceBoundaries)
                        {
                            if (price.Value < boundary)
                                break;
                            target++;
                        }
                        predictedEcpm = price;
                        reason = "Model";
                    }
                    else
                    {
                        reason = "InvalidPrice";
                        AdsLog.Warn($"预测价格无效, format={format}, 使用基准.");
                    }
                }
                catch (Exception exception)
                {
                    reason = "PredictionFailed";
                    AdsLog.Warn($"读取输入或预测失败, format={format}, 使用基准. {exception}");
                }
            }

            // 跳过推理或取值失败时仍可记录候选, 只有真正交给模型的输入才会出现在明细中.
            if (input == null && version == this._version)
                before = this._events?.Snapshot(format);

            // 异步等待或明细回调期间可能已用基准完成展示或已退出, 不发布过期结果.
            if (version != this._version)
                return;
            OriginalTarget = Target = target;
            PredictedEcpm = predictedEcpm;

            // 当前常规选档直接按原预测价查表. 无有效预测时只记录实际采用的基准目标.
            if (summary != null && predictedEcpm.HasValue)
            {
                summary.ReferenceEcpm = predictedEcpm;
                summary.NormalTier = target;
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
