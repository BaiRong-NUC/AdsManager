using System;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision
{
    /// <summary>每轮只预测一次价格, 按该格式的区间选择目标.</summary>
    internal sealed class AdDecision
    {
        private readonly AdUnitConfig _config; // 本格式的价格分界和单元映射.
        private readonly AdTierModel _model; // 可选的本地价格预测函数.
        private readonly IAdStatisticsReader _statistics; // 在推理前读取同格式历史.
        private readonly AdSampleSource _samples; // 未启用采集时仍可读取游戏和环境输入.
        private readonly AdLifecycleEvents _events; // 可选的决策采集入口.
        private readonly Action _changed; // 采用新目标后通知流程层备货.
        private int _version; // 防止旧任务覆盖新一轮或退出后的状态.
        internal AdTier? OriginalTarget { get; private set; } // 本轮首次选档, 退档后仍用于归因.
        internal AdTier? Target { get; private set; } // 当前备货档位, 等待预测时为空.
        internal string TargetId => Target.HasValue ? this._config.UnitId(Target.Value) : null; // 当前备货单元.
        internal double? PredictedEcpm { get; private set; } // 同一轮退档保留原始预测价.
        internal string DecisionId { get; private set; } // 正式采用时分配的关联键.

        /// <summary>绑定预测所需的只读输入与结果出口.</summary>
        /// <param name="config">本格式已校验的价格和单元配置.</param>
        /// <param name="model">价格预测入口.</param>
        /// <param name="statistics">本地统计读取器.</param>
        /// <param name="samples">设备和玩家输入来源.</param>
        /// <param name="events">采集入口.</param>
        /// <param name="changed">目标采用通知.</param>
        internal AdDecision(AdUnitConfig config, AdTierModel model, IAdStatisticsReader statistics,
            AdSampleSource samples, AdLifecycleEvents events, Action changed)
        {
            this._config = config;
            this._model = model;
            this._statistics = statistics;
            this._samples = samples;
            this._events = events;
            this._changed = changed;
        }

        /// <summary>首轮或正常关闭后重新取值, 不等待上轮库存结果.</summary>
        internal void Advance()
        {
            OriginalTarget = Target = null;
            PredictedEcpm = null;
            DecisionId = null;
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
            var captured = this._events?.Sample(format);
            var sample = captured.GetValueOrDefault();
            var target = AdTier.Base;
            double? predictedEcpm = null;
            sample.SelectionReason = this._model == null ? "NoModel" : "NoPriceBands";

            // 没有有效分界配置时保留基准, 避免猜测价格或目标.
            if (this._model != null && this._config.PriceBoundaries != null)
            {
                try
                {
                    // 采集关闭时直接读取宿主, 不因是否上报而改变模型输入.
                    if (!captured.HasValue)
                        this._samples?.Read(format, ref sample);
                    var statistics = this._statistics?.Read(format);
                    if (statistics != null && statistics.Format != format)
                        throw new InvalidOperationException("统计格式与请求不一致.");
                    var input = new AdTierModelInput(format, sample, statistics);
                    sample.LastEcpm = input.LastEcpm;
                    var price = await this._model(input);

                    // 价格恰好命中分界时进入高一档, 第一个梯度从编号 2 开始.
                    if (price >= 0 && price <= double.MaxValue)
                    {
                        target = AdTier.Middle;
                        foreach (var boundary in this._config.PriceBoundaries)
                        {
                            if (price.Value < boundary)
                                break;
                            target++;
                        }
                        predictedEcpm = price;
                        sample.SelectionReason = "Model";
                    }
                    else
                    {
                        sample.SelectionReason = "InvalidPrice";
                        AdsLog.Warn($"预测价格无效, format={format}, 使用基准.");
                    }
                }
                catch (Exception exception)
                {
                    sample.SelectionReason = "PredictionFailed";
                    AdsLog.Warn($"读取输入或预测失败, format={format}, 使用基准. {exception}");
                }
            }

            // 异步完成期间可能已用基准完成展示或已退出, 不发布过期结果.
            if (version != this._version)
                return;
            OriginalTarget = Target = target;
            PredictedEcpm = predictedEcpm;
            DecisionId = this._events?.NewDecisionId();
            this._events?.Decision(format, DecisionId, target, prediction: sample, predictedEcpm: PredictedEcpm);
            if (version == this._version)
                this._changed();
        }
    }
}
