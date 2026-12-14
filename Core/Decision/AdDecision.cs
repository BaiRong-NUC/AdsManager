using System;
using System.Threading.Tasks;
using System.Diagnostics;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Loading;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Statistics;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.History;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision
{
    /// <summary>在宿主调度线程提交目标. 每个已采用的目标只提前计算成功和失败两个后继.</summary>
    internal sealed class AdDecision
    {
        private readonly AdFormat _format; // 此决策负责的广告格式.
        private readonly int _count; // 已配置的档位数量.
        private readonly AdTierModel _model; // 选档模型.
        private readonly IAdDecisionRuntime _runtime; // 设备及历史数据来源.
        private readonly AdDecisionStateHistory _history; // 独立于采集开关的决策状态.
        private readonly IAdStatisticsReader _statistics; // 模型历史统计的唯一来源.
        private readonly string _baseId; // V1 收益窗口对应的基准单元.
        private readonly Action _changed; // 正式采用目标后通知路由.
        private readonly AdLifecycleEvents _events; // 可选的决策事件转换入口.
        private Task<Prediction> _success; // 目标成功时的预测分支.
        private Task<Prediction> _failure; // 目标失败时的预测分支.
        private Task<Plan> _next; // 当前结果对应的下一轮候选.
        private bool? _available; // 是否已经确认本轮目标可用.
        private bool _advanceRequested; // 是否已收到换轮请求.
        private int _version; // 用于丢弃旧预测结果的版本.
        private bool _stopped; // 退出后停止接受反馈.
        internal bool WaitingForOutcome => this._advanceRequested;
        internal AdTier? Target { get; private set; } // 当前已正式采用的目标.
        internal string DecisionId { get; private set; } // 正式采用时生成, 等待预测时为空.

        private sealed class Prediction
        {
            internal AdTier Tier; // 模型结果或异常回退档位.
            internal AdTrainingSample? Input; // 模型启动时的输入, 不含等待期间到达的事件.
        }

        /// <summary>每个候选只携带自己的目标与下一步推理任务, 不引用库存或加载器.</summary>
        private sealed class Plan
        {
            internal Prediction Choice; // 候选目标和原始输入.
            internal Task<Prediction> Success; // 成功后的预测结果.
            internal Task<Prediction> Failure; // 失败后的预测结果.
        }

        /// <summary>读取同格式历史并提前开始首轮推理.</summary>
        /// <param name="format">决策所属格式.</param>
        /// <param name="count">可供选择的档数.</param>
        /// <param name="model">可替换的异步模型.</param>
        /// <param name="runtime">真实设备和历史存储, 独立核心场景可省略.</param>
        /// <param name="changed">正式采用新目标时通知路由重新检查已有库存.</param>
        /// <param name="events">可选的生命周期采集入口.</param>
        /// <param name="statistics">同格式统计读取接口.</param>
        /// <param name="baseId">当前基准单元.</param>
        internal AdDecision(AdFormat format, int count, AdTierModel model, IAdDecisionRuntime runtime,
            Action changed, AdLifecycleEvents events, IAdStatisticsReader statistics, string baseId)
        {
            this._format = format;
            this._count = count;
            this._model = model;
            this._runtime = runtime;
            this._changed = changed;
            this._events = events;
            this._history = new AdDecisionStateHistory(format, runtime);
            this._statistics = statistics;
            this._baseId = baseId;
        }

        /// <summary>在创建路由后开始首轮, 此时 SDK 可以尚未就绪.</summary>
        internal void Start()
        {
            var snapshot = this._history.Snapshot();
            _ = AdoptAsync(PrepareAsync(PredictAsync(snapshot), snapshot, this._version), this._version);
        }

        /// <summary>根据真实结果或已有缓存选择后继. 重复回调不产生新轮次.</summary>
        /// <param name="available">目标档已就绪或请求失败.</param>
        /// <param name="source">实际加载或复用库存的来源, 无关联请求时为空.</param>
        private void Resolve(bool available, AdLoadContext source)
        {
            if (!Target.HasValue || this._available.HasValue || this._stopped)
            {
                return;
            }

            // 成败已知后只展开命中分支, 提前准备下一轮的两个候选.
            this._available = available;
            this._history.RecordTarget(Target.Value, available);
            this._events?.Decision(this._format, DecisionId, Target.Value, available, source);
            this._next = PrepareAsync(available ? this._success : this._failure, this._history.Snapshot(), this._version);
            if (this._advanceRequested)
            {
                Advance();
            }
        }

        /// <summary>外部再次请求已失败的同档时, 用重试的真实结果决定该档后继.</summary>
        internal void BeginTargetRetry()
        {
            // 未消费的失败候选可能已经算完. 这次实际重试有自己的成败结果.
            if (this._available == false)
            {
                ResetTargetOutcome();
            }
        }

        /// <summary>原目标失效或开始重试时丢弃旧预测, 保留历史和已收到的换轮请求.</summary>
        private void ResetTargetOutcome()
        {
            this._available = null;
            this._next = null;
        }

        /// <summary>本轮已被消耗. 若原目标仍在途, 等其真实结果后再提交下一轮.</summary>
        internal void Advance()
        {
            // 推理期间消耗的基准只需独立补货, 不提前消费尚未发布的新目标.
            if (this._stopped || !Target.HasValue)
            {
                return;
            }
            this._advanceRequested = true;
            if (this._next == null)
            {
                return;
            }

            // 待采用的推理任务可能已经完成. 等待期间路由仍可使用和补充基准.
            var next = this._next;
            this._next = null;
            this._available = null;
            this._advanceRequested = false;
            Target = null;
            DecisionId = null;
            _ = AdoptAsync(next, this._version);
        }

        /// <summary>使退出会话的迟到推理失效.</summary>
        internal void Stop()
        {
            this._stopped = true;
            this._version++;
        }

        /// <summary>加载历史使用请求时的目标, 分支选择只看当前目标.</summary>
        /// <param name="result">库存确认的真实结果, 不依赖采集开关.</param>
        internal void RecordLoad(AdLoadResult result)
        {
            var source = result.Source;
            if (this._stopped || !source.ActualTier.HasValue)
                return;

            // 只把选档所需字段交给历史快照, 不保存事件、请求 ID 或任务引用.
            var tier = source.ActualTier.Value;
            AdsLog.Info($"加载反馈, format={source.Format}, target={source.TargetTier}, tier={tier}, id={source.AdUnitId}, success={result.Success}, reason={result.Reason}.");
            this._history.RecordLoad(source.TargetTier, tier, result.Success, result.Reason);
            ReportAvailability(tier, result.Success, source);
        }

        /// <summary>复用缓存、禁用或等待补货时只更新目标可用性, 不重复记录加载.</summary>
        /// <param name="tier">实际单元档位.</param>
        /// <param name="available">可用为 true, 不可用为 false, 等待补货为空.</param>
        /// <param name="source">确认结果时关联的原请求.</param>
        internal void ReportAvailability(AdTier tier, bool? available, AdLoadContext source)
        {
            if (this._stopped || tier != Target)
                return;

            // 等待补货只撤销旧结果, 实际失败后才能选择失败分支.
            if (available.HasValue)
                Resolve(available.Value, source);
            else
                ResetTargetOutcome();
        }

        /// <summary>保存平台确认的实际展示档. 收益独立到达时再计算 eCPM.</summary>
        /// <param name="tier">展示会话实际使用的档位.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordDisplay(AdTier? selected, AdTier tier)
        {
            if (this._stopped)
            {
                return;
            }
            this._history.RecordDisplay(selected, tier);
        }

        /// <summary>收益事件交给统计层后刷新尚未采用的推理, 决策层不再保存金额.</summary>
        internal void RefreshAfterRevenue()
        {
            if (this._stopped || this._statistics == null)
            {
                return;
            }

            // 已发布的目标仍服务本轮. 只用新收益更新尚未采用的任务.
            this._version++;
            if (!Target.HasValue)
            {
                Start();
                return;
            }
            var snapshot = this._history.Snapshot();
            this._success = Branch(Target.Value, true, snapshot);
            this._failure = Branch(Target.Value, false, snapshot);
            if (this._available.HasValue)
            {
                this._next = PrepareAsync(this._available.Value ? this._success : this._failure, snapshot, this._version);
            }
        }

        /// <summary>把模型结果绑定到两个假设分支, 仅在结果仍属当前版本时展开.</summary>
        /// <param name="prediction">当前或命中分支的推理任务.</param>
        /// <param name="snapshot">产生该轮决策时的历史.</param>
        /// <param name="version">收入输入和运行会话的版本.</param>
        /// <returns>待采用的计划, 过期时返回 null.</returns>
        private async Task<Plan> PrepareAsync(Task<Prediction> prediction, AdDecisionHistory snapshot, int version)
        {
            var choice = await prediction;
            if (version != this._version || this._stopped)
            {
                return null;
            }
            return new Plan { Choice = choice, Success = Branch(choice.Tier, true, snapshot), Failure = Branch(choice.Tier, false, snapshot) };
        }

        /// <summary>发布本轮目标并唤醒路由. 候选计算本身不能发出广告请求.</summary>
        /// <param name="pending">本轮计划.</param>
        /// <param name="version">开始等待时的有效版本.</param>
        private async Task AdoptAsync(Task<Plan> pending, int version)
        {
            var cached = pending.IsCompleted;
            var timer = Stopwatch.StartNew();
            var plan = await pending;
            if (plan == null || version != this._version || this._stopped)
            {
                return;
            }
            Target = plan.Choice.Tier;
            DecisionId = this._events?.NewDecisionId();
            this._success = plan.Success;
            this._failure = plan.Failure;
            AdsLog.Info($"采用本轮决策, format={this._format}, tier={(int)plan.Choice.Tier}, ready={cached}, waitMs={timer.ElapsedMilliseconds}.");
            // 路由收到通知后可能同步发单, 因此先记录正式决策.
            this._events?.Decision(this._format, DecisionId, plan.Choice.Tier, prediction: plan.Choice.Input);
            this._changed();
        }

        /// <summary>在副本上构造单次成功或失败假设.</summary>
        /// <param name="tier">假设发生结果的目标档.</param>
        /// <param name="available">该档是否可用.</param>
        /// <param name="history">当前真实输入.</param>
        /// <returns>该假设下的下一档.</returns>
        private Task<Prediction> Branch(AdTier tier, bool available, AdDecisionHistory history)
        {
            var copy = history.Copy();
            copy.LastTarget = (int)tier;
            copy.TargetAvailable = available;
            return PredictAsync(copy, available);
        }

        /// <summary>调用模型并校验档位, 模型异常或配置越界时采用基准.</summary>
        /// <param name="snapshot">与真实历史隔离的输入.</param>
        /// <param name="assumption">预推分支假设, 首轮使用真实历史时为空.</param>
        /// <returns>本格式可用的档位.</returns>
        private async Task<Prediction> PredictAsync(AdDecisionHistory snapshot, bool? assumption = null)
        {
            // 首先冻结输入与事件截止序号, 未采用的候选不会产生决策事件.
            var captured = this._events?.Sample(this._format);
            var sample = captured.GetValueOrDefault();
            sample.PreviousTier = snapshot.LastTarget > 0 ? snapshot.LastTarget : (int?)null;
            sample.PreviousActualTier = snapshot.LastDisplayedTier > 0 ? snapshot.LastDisplayedTier : (int?)null;
            sample.AssumedAvailable = assumption;
            sample.PreviousAvailable = snapshot.LastTarget > 0 ? snapshot.TargetAvailable : (bool?)null;
            AdStatisticsSnapshot statistics = null;
            try
            {
                // 统计不可用时保留原有规则输入, 不从旧决策文件猜测收入.
                statistics = this._statistics?.Read(this._format);
                if (statistics != null && statistics.Format != this._format)
                {
                    AdsLog.Warn($"统计格式不匹配, format={this._format}, 忽略该快照.");
                    statistics = null;
                }
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取统计失败, format={this._format}, 使用无统计输入. {exception}");
            }
            try
            {
                // 固定本次推理的输入, 历史中尚无目标时传入 null.
                var input = new AdTierModelInput(
                    this._format,
                    this._count,
                    this._runtime?.Device,
                    snapshot,
                    statistics,
                    this._baseId);
                sample.LastEcpm = input.LastEcpm;
                var result = await this._model.PredictAsync(input);
                var highestConfiguredTier = (AdTier)this._count;
                if (result >= AdTier.Base && result <= highestConfiguredTier)
                {
                    sample.SelectionReason = this._model.GetType() == typeof(AdTierModel) ? "Rule" : "Model";
                    return new Prediction { Tier = result, Input = captured.HasValue ? sample : (AdTrainingSample?)null };
                }
                sample.SelectionReason = "InvalidTier";
                AdsLog.Warn($"模型档位越界, format={this._format}, tier={(int)result}, 使用基准.");
            }
            catch (Exception exception)
            {
                sample.SelectionReason = "PredictionFailed";
                AdsLog.Warn($"模型推理失败, format={this._format}, 使用基准. {exception}");
            }
            return new Prediction { Tier = AdTier.Base, Input = captured.HasValue ? sample : (AdTrainingSample?)null };
        }
    }
}
