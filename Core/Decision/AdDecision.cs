using System;
using System.Threading.Tasks;
using System.Diagnostics;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Revenue;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision
{
    /// <summary>在宿主调度线程提交目标. 每个已采用的目标只提前计算成功和失败两个后继.</summary>
    internal sealed class AdDecision
    {
        private readonly AdFormat _format;
        private readonly int _count;
        private readonly AdTierModel _model;
        private readonly IAdDecisionRuntime _runtime;
        private readonly AdRevenueHistory _revenue;
        private readonly Action _changed;
        private Task<AdTier> _success;
        private Task<AdTier> _failure;
        private Task<Plan> _next;
        private bool? _available;
        private bool _advanceRequested;
        private int _version;
        private bool _stopped;
        internal bool WaitingForOutcome => this._advanceRequested;
        internal AdTier? Target { get; private set; }

        /// <summary>每个候选只携带自己的目标与下一步推理任务, 不引用库存或加载器.</summary>
        private sealed class Plan
        {
            internal AdTier Target;
            internal Task<AdTier> Success;
            internal Task<AdTier> Failure;
        }

        /// <summary>读取同格式历史并提前开始首轮推理.</summary>
        /// <param name="format">决策所属格式.</param>
        /// <param name="count">可供选择的档数.</param>
        /// <param name="model">可替换的异步模型.</param>
        /// <param name="runtime">真实设备和历史存储, 独立核心场景可省略.</param>
        /// <param name="changed">正式采用新目标时通知路由重新检查已有库存.</param>
        internal AdDecision(AdFormat format, int count, AdTierModel model, IAdDecisionRuntime runtime, Action changed)
        {
            this._format = format;
            this._count = count;
            this._model = model;
            this._runtime = runtime;
            this._changed = changed;
            this._revenue = new AdRevenueHistory(format, runtime);
        }

        /// <summary>在创建路由后开始首轮, 此时 SDK 可以尚未就绪.</summary>
        internal void Start()
        {
            var snapshot = this._revenue.Snapshot();
            _ = AdoptAsync(PrepareAsync(PredictAsync(snapshot), snapshot, this._version), this._version);
        }

        /// <summary>根据真实结果或已有缓存选择后继. 重复回调不产生新轮次.</summary>
        /// <param name="available">目标档已就绪或请求失败.</param>
        internal void Resolve(bool available)
        {
            if (!Target.HasValue || this._available.HasValue || this._stopped)
            {
                return;
            }

            // 成败已知后只展开命中分支, 提前准备下一轮的两个候选.
            this._available = available;
            this._revenue.RecordTarget(Target.Value, available);
            this._next = PrepareAsync(available ? this._success : this._failure, this._revenue.Snapshot(), this._version);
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
        internal void ResetTargetOutcome()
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
            _ = AdoptAsync(next, this._version);
        }

        /// <summary>使退出会话的迟到推理失效.</summary>
        internal void Stop()
        {
            this._stopped = true;
            this._version++;
        }

        /// <summary>将加载反馈归入实际请求的档位.</summary>
        /// <param name="tier">实际请求档位.</param>
        /// <param name="success">真实平台结果.</param>
        /// <param name="reason">失败详情.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordLoad(AdTier? selected, AdTier tier, bool success, string reason)
        {
            this._revenue.RecordLoad(selected, tier, success, reason);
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
            this._revenue.RecordDisplay(selected, tier);
        }

        /// <summary>记录已归属的单次展示收益, 用实际收入刷新尚未采用的推理.</summary>
        /// <param name="tier">实际展示档.</param>
        /// <param name="unit">实际单元.</param>
        /// <param name="placement">业务版位.</param>
        /// <param name="usd">本次展示的美元收入.</param>
        /// <param name="network">胜出渠道.</param>
        /// <param name="precision">收入精度.</param>
        /// <param name="selected">在真实请求或展示发生时绑定的决策目标.</param>
        internal void RecordRevenue(AdTier? selected, AdTier tier, string unit, string placement, double usd, string network, string precision)
        {
            if (this._stopped)
            {
                return;
            }
            this._revenue.RecordRevenue(selected, tier, unit, placement, usd, network, precision);

            // 已发布的目标仍服务本轮. 只用新收益更新尚未采用的任务.
            this._version++;
            if (!Target.HasValue)
            {
                Start();
                return;
            }
            var snapshot = this._revenue.Snapshot();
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
        private async Task<Plan> PrepareAsync(Task<AdTier> prediction, AdDecisionHistory snapshot, int version)
        {
            var tier = await prediction;
            if (version != this._version || this._stopped)
            {
                return null;
            }
            return new Plan { Target = tier, Success = Branch(tier, true, snapshot), Failure = Branch(tier, false, snapshot) };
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
            Target = plan.Target;
            this._success = plan.Success;
            this._failure = plan.Failure;
            AdsLog.Info($"采用本轮决策, format={this._format}, tier={(int)plan.Target}, ready={cached}, waitMs={timer.ElapsedMilliseconds}.");
            this._changed();
        }

        /// <summary>在副本上构造单次成功或失败假设.</summary>
        /// <param name="tier">假设发生结果的目标档.</param>
        /// <param name="available">该档是否可用.</param>
        /// <param name="history">当前真实输入.</param>
        /// <returns>该假设下的下一档.</returns>
        private Task<AdTier> Branch(AdTier tier, bool available, AdDecisionHistory history)
        {
            var copy = history.Copy();
            copy.LastTarget = (int)tier;
            copy.TargetAvailable = available;
            return PredictAsync(copy);
        }

        /// <summary>调用模型并校验档位, 模型异常或配置越界时采用基准.</summary>
        /// <param name="snapshot">与真实历史隔离的输入.</param>
        /// <returns>本格式可用的档位.</returns>
        private async Task<AdTier> PredictAsync(AdDecisionHistory snapshot)
        {
            try
            {
                // 固定本次推理的输入, 历史中尚无目标时传入 null.
                var input = new AdTierModelInput(
                    this._format,
                    this._count,
                    this._runtime?.Device,
                    snapshot.LastTarget > 0 ? (AdTier?)snapshot.LastTarget : null,
                    snapshot.TargetAvailable,
                    snapshot.LastEcpm);
                var result = await this._model.PredictAsync(input);
                var highestConfiguredTier = (AdTier)this._count;
                if (result >= AdTier.Base && result <= highestConfiguredTier)
                {
                    return result;
                }
                AdsLog.Warn($"模型档位越界, format={this._format}, tier={(int)result}, 使用基准.");
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"模型推理失败, format={this._format}, 使用基准. {exception}");
            }
            return AdTier.Base;
        }
    }
}
