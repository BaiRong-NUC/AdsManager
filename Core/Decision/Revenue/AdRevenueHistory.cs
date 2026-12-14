using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision.Revenue
{
    /// <summary>按广告格式维护真实的目标、加载、展示和收益历史, 通过运行环境恢复与保存.</summary>
    internal sealed class AdRevenueHistory
    {
        private readonly AdFormat _format; // 决策快照所属的广告格式.
        private readonly IAdDecisionRuntime _runtime; // 独立于事件接收器的快照读写接口.
        private readonly AdDecisionHistory _history; // 当前选档需要的最新反馈, 不保存事件明细.

        /// <summary>恢复同格式的历史反馈, 无记录或读取失败时从空历史开始.</summary>
        /// <param name="format">记录所属的广告格式.</param>
        /// <param name="runtime">按格式读写历史的运行环境.</param>
        internal AdRevenueHistory(AdFormat format, IAdDecisionRuntime runtime)
        {
            this._format = format;
            this._runtime = runtime;
            try
            {
                this._history = runtime?.Read(format)?.Copy() ?? new AdDecisionHistory();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"恢复决策历史失败, format={format}, 使用冷启动规则. {exception}");
                this._history = new AdDecisionHistory();
            }
        }

        /// <summary>复制当前真实历史供决策层推理.</summary>
        /// <returns>与后续反馈隔离的快照.</returns>
        internal AdDecisionHistory Snapshot() => this._history.Copy();

        /// <summary>记录本轮目标的真实可用状态, 供下一次启动时恢复.</summary>
        /// <param name="target">本轮已采用的目标档.</param>
        /// <param name="available">该目标的实际可用状态.</param>
        internal void RecordTarget(AdTier target, bool available)
        {
            this._history.LastTarget = (int)target;
            this._history.TargetAvailable = available;
            Save();
        }

        /// <summary>将加载反馈归入实际请求的档位.</summary>
        /// <param name="tier">实际请求档位.</param>
        /// <param name="success">真实平台结果.</param>
        /// <param name="reason">失败详情.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordLoad(AdTier? selected, AdTier tier, bool success, string reason)
        {
            this._history.LastLoadTarget = (int)(selected ?? 0);
            this._history.LastRequestedTier = (int)tier;
            this._history.LastLoadSucceeded = success;
            if (!success)
            {
                this._history.LastFailedTier = (int)tier;
                this._history.FailureReason = reason;
            }
            Save();
        }

        /// <summary>保存平台确认的实际展示档. 收益独立到达时再计算 eCPM.</summary>
        /// <param name="tier">展示会话实际使用的档位.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordDisplay(AdTier? selected, AdTier tier)
        {
            this._history.LastDisplayTarget = (int)(selected ?? 0);
            this._history.LastDisplayedTier = (int)tier;
            Save();
        }

        /// <summary>按原展示的档位和版位保存收益, 并计算本次展示的 eCPM.</summary>
        /// <param name="tier">实际展示档.</param>
        /// <param name="unit">实际单元.</param>
        /// <param name="placement">业务版位.</param>
        /// <param name="usd">本次展示的美元收入.</param>
        /// <param name="network">胜出渠道.</param>
        /// <param name="precision">收入精度.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordRevenue(AdTier? selected, AdTier tier, string unit, string placement, double usd, string network, string precision)
        {
            this._history.LastRevenueUsd = usd;
            this._history.LastPaidTarget = (int)(selected ?? 0);
            // 关闭可能先于收益, 因此实际档位来自该次展示, 而非当前决策.
            this._history.LastPaidTier = (int)tier;
            this._history.LastPaidUnit = unit;
            this._history.LastPaidPlacement = placement;
            this._history.LastEcpm = usd * 1000;
            this._history.Network = network;
            this._history.Precision = precision;
            Save();
        }

        /// <summary>保存真实事件, 存储不可用时本次运行继续使用内存历史.</summary>
        private void Save()
        {
            try
            {
                this._runtime?.Save(this._format, this._history.Copy());
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"保存决策历史失败, format={this._format}, 继续使用内存记录. {exception}");
            }
        }
    }
}
