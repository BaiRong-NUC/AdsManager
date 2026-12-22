using System;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Inventory.Maintenance;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Flow.Preload
{
    /// <summary>当前选择的实际结果, 供会话和采集共同使用.</summary>
    internal struct AdReservation
    {
        internal AdUnitInventory Unit; // 已占用单元, 无库存时为空.
        internal AdTier Actual; // 成功占用时的档位.
        internal bool? TargetReady; // 原目标状态, 未查或查询异常时为空.
        internal bool? BaseReady; // 基准状态, 未查或查询异常时为空.
        internal string FallbackReason; // 原目标是梯度且占用基准时的选择原因.
    }

    /// <summary>协调单格式的选档时机、备货顺序和展示兜底.</summary>
    public sealed class AdPreloadFlow
    {
        /// <summary>首轮选档由构造或首次备货触发, 同步回调重入时只允许外层继续发单.</summary>
        private enum InitialSelection
        {
            Pending,
            Selecting,
            Started
        }

        private readonly AdInventory _inventory; // 各格式共享的单元库存.
        private readonly AdDecision _decision; // 当前格式的价格预测和单元选择.
        private readonly AdInventoryMaintenance _maintenance; // 当前格式独立的维护任务.
        private readonly AdUnitConfig _units; // 同一配置用于选档和库存核对.
        private readonly IAdProbeLedger _ledger; // 有本地统计时可登记真实发单.
        private readonly IScheduler _scheduler; // 供未消费的上探轮次安排到期任务.
        private readonly AdLifecycleEvents _events; // 复用发单时钟和决策键.
        private AdProbeRound _probe; // 已选中的上探, 结束后恢复常规需求.
        private InitialSelection _initialSelection; // 首轮预测的启动状态, 与后续轮次临时暂停发单分开.
        private bool _ready; // 宿主已允许发单.
        private bool _stopped; // 退出后停止备货.
        private string _lastOpportunityDecisionId; // 最近进入选库存阶段的决策, 同轮退档或回调重入时只标记一次.
        private AdLoadReason _reason; // 异步预测完成后沿用的备货原因.
        internal AdFormat Format { get; } // 当前广告格式.
        internal string BaseId { get; } // 常备的基准单元.
        private AdTier? Target => this._decision.Target; // 实际尝试的目标档位.
        internal AdTier? OriginalTarget => this._decision.OriginalTarget; // 本轮展示归因的原始目标.
        internal AdDecisionOrigin Origin => this._decision.Origin; // 请求时可见的地区、版本和决策标识.
        internal bool ProbeBusy => Origin?.IsProbe == true && this._probe?.CanBind != true; // 阻止首发登记或会话结束时重入同一上探.

        /// <summary>建立单格式流程. 托管入口在首次备货时选档, 直接构造的独立流程沿用提前预测.</summary>
        /// <param name="loader">共享加载入口.</param>
        /// <param name="units">本格式单元与价格分界.</param>
        /// <param name="isReady">平台实时库存查询.</param>
        /// <param name="model">可选价格预测函数.</param>
        /// <param name="scheduler">宿主调度器.</param>
        /// <param name="config">可选宿主输入、特征历史和退档开关.</param>
        public AdPreloadFlow(AdPreloader loader, AdUnitConfig units, Func<AdFormat, string, bool> isReady,
            AdTierModel model = null, IScheduler scheduler = null, AdFlowConfig config = null)
        {
            if (units == null)
                throw new ArgumentNullException(nameof(units));
            this._inventory = loader?.Inventory ?? throw new ArgumentNullException(nameof(loader));
            this._units = units;
            this._events = loader.Events;
            this._scheduler = scheduler;
            this._ledger = config?.Statistics as IAdProbeLedger;
            Format = units.Format;
            BaseId = units.UnitId(AdTier.Base);

            // 先完成组装, 同步预测也能立即登记目标.
            this._maintenance = new AdInventoryMaintenance(loader, isReady, scheduler, Lower, config?.LowerOnLoadFailure ?? true);
            Func<AdDecisionSummary, string> checkStock = this._ledger == null ? null : (Func<AdDecisionSummary, string>)CheckProbeStock;
            this._decision = new AdDecision(units, model, config?.Statistics, config?.ModelContext, loader.Events, ApplyTarget, checkStock);
            // 独立 AdFlow 的调用方可以在预加载之前读取预测. 托管入口的国家码此时尚不可用.
            if (config?.WaitForFirstPreload != true)
                StartInitialSelection();
        }

        /// <summary>只启动首轮预测. 同步结果仅登记需求, 异步结果返回前允许 Base 先备货.</summary>
        private void StartInitialSelection()
        {
            this._initialSelection = InitialSelection.Selecting;
            this._decision.Advance();
            this._initialSelection = InitialSelection.Started;
        }

        /// <summary>仅首次就绪时自动备货.</summary>
        internal void PreloadOnStartup()
        {
            if (!this._ready)
                Prepare(AdLoadReason.Startup);
        }

        /// <summary>检查基准和当前目标的库存缺口.</summary>
        /// <returns>是否真实发单.</returns>
        public bool TryPreload()
        {
            // 如果是本次手动调用发现上探失效, 由当前入口负责备货并返回真实发单结果.
            var recovered = ReviewProbe(deferPreload: true);
            return Prepare(recovered ? AdLoadReason.ProbeRecovery : AdLoadReason.Preload);
        }

        /// <summary>先保基准, 再尝试当前价格单元.</summary>
        /// <param name="reason">备货原因.</param>
        /// <returns>任一库存发单时为真.</returns>
        private bool Prepare(AdLoadReason reason)
        {
            // 读取宿主和投递决策均可同步重入. 首轮需求登记完成前, 嵌套请求不能抢先发单.
            if (this._stopped || this._initialSelection == InitialSelection.Selecting)
                return false;
            if (this._initialSelection == InitialSelection.Pending)
            {
                StartInitialSelection();
                if (this._stopped)
                    return false;
            }

            // 同步选档通过 ApplyTarget 写入需求后, 由本次入口统一发单并返回实际发单结果.
            this._ready = true;
            this._reason = reason;
            // 异步预测尚未正式采用时, 先发出的基准也应保留本轮已读取的地区与版本.
            if (!Target.HasValue)
                UpdateDemand();
            var requested = this._maintenance.Ensure(this._inventory.GetOrCreate(Format, BaseId), AdTier.Base, reason);
            return PrepareTarget(reason) || requested;
        }

        /// <summary>预测未返回或已退至基准时不重复请求.</summary>
        /// <param name="reason">备货原因.</param>
        /// <returns>目标是否发单.</returns>
        private bool PrepareTarget(AdLoadReason reason)
        {
            if (this._stopped || !Target.HasValue || Target == AdTier.Base)
                return false;
            // 上探的第二次发单只允许由高档的加载失败触发, 手动预加载不能补发.
            if (Origin?.IsProbe == true && reason != AdLoadReason.ProbeNormal)
                return false;
            var unit = this._inventory.GetOrCreate(Format, this._decision.TargetId);
            return this._maintenance.Ensure(unit, Target.Value, reason);
        }

        /// <summary>采用预测结果, 平台未就绪时仅更新需求.</summary>
        private void ApplyTarget()
        {
            // 只有正式选档重置本格式的请求额度. 退档和同档补货均沿用当前预算.
            this._maintenance.BeginRound();
            UpdateDemand();
            if (Origin?.IsProbe == true)
            {
                StartProbe();
                return;
            }
            if (this._ready)
                Prepare(this._reason);
        }

        /// <summary>真实加载前要求基准经平台确认可用, 两个价格单元都可以立即新发请求.</summary>
        /// <param name="summary">本轮候选及待填充的基准复核结果.</param>
        /// <returns>不能上探时返回原因, 允许发单时为空.</returns>
        private string CheckProbeStock(AdDecisionSummary summary)
        {
            // 库存查询可同步重入, 必须在查询之后再核对两个单元.
            summary.BaseReady = ReadyValue(this._maintenance.CheckBase());
            if (summary.BaseReady != true)
                return "BaseNotReady";
            if (this._maintenance.HasGradient || !(summary.NormalTier is { } normal) || !(summary.ProbeTier is { } higher) ||
                !CanRequest(normal) || !CanRequest(higher))
                return "CandidateUnavailable";
            return null;
        }

        /// <summary>按配置检查已有单元, 不为候选评估创建或释放库存.</summary>
        /// <param name="tier">本轮常规档或上探档.</param>
        /// <returns>单元尚未创建或当前允许新发单时为真.</returns>
        private bool CanRequest(AdTier tier) =>
            !this._inventory.TryGet(Format, this._units.UnitId(tier), out var unit) || unit.CanRequest;

        /// <summary>只有正式选档通知能够发出上探高档, 原常规档由明确的高档失败回调触发.</summary>
        private void StartProbe()
        {
            var round = new AdProbeRound(this._units, Origin, this._decision.ClosedShowId, this._ledger, this._scheduler, ExpireProbe);
            this._probe = round;

            // 决策事件与底价提供方可能同步改变库存. 复核实际冻结的 N 和 H, 不从高档反推常规档.
            var tier = Target.GetValueOrDefault();
            if (this._decision.BackupTier is { } normal && tier > normal &&
                round.InvalidReason(this._events.UtcNow) == null && this._maintenance.CheckBase() == AdReadiness.Ready &&
                this._probe == round && !this._maintenance.HasGradient && CanRequest(normal) && CanRequest(tier))
            {
                var unit = this._inventory.GetOrCreate(Format, this._decision.TargetId);
                this._maintenance.Ensure(unit, tier, AdLoadReason.Closed, round.Commit);
            }

            // 未取得发单权或存档失败时终止未发动作. 平台调用抛错已登记, 由加载终态处理后备档.
            if (this._probe == round && !round.Started)
                ResumeNormal("NotIssued");
        }

        /// <summary>调度回调仅能结束发起它的未消费轮次.</summary>
        /// <param name="round">等待到期的原上探.</param>
        private void ExpireProbe(AdProbeRound round)
        {
            if (this._probe == round)
                ResumeNormal("Expired");
        }

        /// <summary>在手动备货、回前台及选库存前检查时钟与配置, 已绑定机会继续用原来源.</summary>
        /// <param name="deferPreload">手动预加载入口需要自行发单并返回结果时为真.</param>
        /// <returns>本次是否结束了未消费的上探.</returns>
        private bool ReviewProbe(bool deferPreload = false)
        {
            var round = this._probe;
            if (round == null)
                return false;
            var reason = round.InvalidReason(this._events.UtcNow);
            if (reason == null || this._probe != round)
                return false;
            ResumeNormal(reason, deferPreload);
            return true;
        }

        /// <summary>结束未正常关闭的上探, 单独恢复常规需求, 不复用上一笔关闭触发新的上探.</summary>
        /// <param name="reason">机会失败、过期或配置失效的原因.</param>
        /// <param name="deferPreload">是否由当前手动预加载操作接手发单.</param>
        private void ResumeNormal(string reason, bool deferPreload = false)
        {
            FinishProbe(reason);
            Advance(null, AdLoadReason.ProbeRecovery, deferPreload);
        }

        /// <summary>清除本轮状态再调用登记入口, 避免重复结束或迟到的超时回调影响新一轮.</summary>
        /// <param name="reason">实际机会结果或提前结束原因.</param>
        private void FinishProbe(string reason)
        {
            var round = this._probe;
            this._probe = null;
            round?.Finish(reason);
        }

        /// <summary>常规轮尝试相邻低档, 上探轮尝试原常规档. 两者的第二档失败后都直接使用基准.</summary>
        /// <param name="failed">实际失败的档位.</param>
        private void Lower(AdTier failed)
        {
            if (this._stopped)
                return;
            // 首次机会已进入选库存或窗口已失效时, 禁止迟到的高档失败再触发后备请求.
            var probe = Origin?.IsProbe == true;
            if (probe && (this._probe?.CanBind != true || ReviewProbe()))
                return;
            if (!this._decision.TryLower(failed, this._maintenance.CanLoadGradient))
                return;

            // 更新需求时保留原始目标、决策 ID 与参考价, 基准继续使用自己已有的加载或退避.
            UpdateDemand();
            PrepareTarget(probe ? AdLoadReason.ProbeNormal : AdLoadReason.LowerTier);
        }

        /// <summary>同步当前备货需求, 保留首次预测供加载事件归因.</summary>
        private void UpdateDemand() => this._maintenance.SetTarget(Target, this._decision.TargetId,
            Origin, OriginalTarget, this._decision.PredictedEcpm);

        /// <summary>预览本格式的库存, 不绑定上探机会或改变本轮需求.</summary>
        /// <returns>流程已启动、允许选库存并且至少有一个单元就绪时为真.</returns>
        internal bool IsReady() => this._ready && !this._stopped && !ProbeBusy && this._maintenance.HasReadyInventory();

        /// <summary>按可用估值与梯度优先级申请展示, 查询时不创建库存.</summary>
        /// <param name="unit">成功占用的库存, 缺货时为空.</param>
        /// <returns>本次是否取得占用权.</returns>
        public bool TryReserveForShow(out AdUnitInventory unit)
        {
            ReviewProbe();
            unit = ReserveForShow().Unit;
            return unit != null;
        }

        /// <summary>只在通过格式和全屏互斥检查后登记业务机会, 无库存也消耗本轮首次标记.</summary>
        /// <returns>是否首次进入选库存, 未正式采用决策时为空.</returns>
        internal bool? BeginOpportunity()
        {
            ReviewProbe();
            this._probe?.Bind();
            if (Origin?.Id == null)
                return null;
            var first = this._lastOpportunityDecisionId != Origin.Id;
            this._lastOpportunityDecisionId = Origin.Id;
            return first;
        }

        /// <summary>首个有效机会没有库存时立即结束上探, 常规轮继续等待原请求.</summary>
        internal void NoInventory()
        {
            if (this._probe != null)
                ResumeNormal("NoInventory");
        }

        /// <summary>先复核估值更高的库存, 缺少可比价格时优先梯度, 每份库存至多复核一次.</summary>
        /// <returns>占用结果和实际观察到的就绪状态.</returns>
        internal AdReservation ReserveForShow()
        {
            var result = new AdReservation();
            if (this._stopped)
                return result;

            // Base 垫播、上探到期或异步选档都不会丢弃原梯度. 复核结果仅能写入实际检查过的档位.
            var original = OriginalTarget;
            var current = this._maintenance.ActiveTier ?? Target;
            var unavailable = AdReadiness.LoadFailed;
            if (current.HasValue && current != AdTier.Base)
            {
                // 仅在两份就绪库存都有有效估值且基准严格更高时先查基准. 未消费的梯度继续保留.
                var id = this._units.UnitId(current.Value);
                var preferBase = ReadyValueUsd(BaseId) > ReadyValueUsd(id);
                if (preferBase)
                {
                    ReserveBase(ref result, original, "HigherBaseValue");
                    if (result.Unit != null)
                        return result;
                }

                // 梯度仍在加载时只读状态, 无需等待回调. 退档后不把后备档状态当作原目标就绪度.
                var status = Reserve(id, current.Value, out var candidate);
                unavailable = status;
                if (current == original)
                    result.TargetReady = ReadyValue(status);
                if (status == AdReadiness.Ready)
                {
                    result.Unit = candidate;
                    result.Actual = current.Value;
                }
                if (result.Unit != null || preferBase)
                    return result;
            }

            // 当前没有梯度或梯度未通过复核时, 本次机会由已有基准接手.
            ReserveBase(ref result, original, unavailable.ToString());
            return result;
        }

        /// <summary>只读取本地已就绪库存的加载估值, 避免为比较价格额外调用平台.</summary>
        /// <param name="id">待比较的广告单元.</param>
        /// <returns>可比较的单次美元估值, 缺货或价格未知时为空.</returns>
        private double? ReadyValueUsd(string id) =>
            this._inventory.TryGet(Format, id, out var unit) && unit.State == AdUnitInventoryState.Ready
                ? unit.LoadContext?.ValueUsd : null;

        /// <summary>复核基准并记录实际选择原因, 原目标为基准时共用复核结果.</summary>
        /// <param name="result">本次机会已观察到的库存状态与占用结果.</param>
        /// <param name="original">本轮首次选择的目标.</param>
        /// <param name="reason">改用基准的原因, 仅原目标为梯度且取得基准时记录.</param>
        private void ReserveBase(ref AdReservation result, AdTier? original, string reason)
        {
            var baselineStatus = Reserve(BaseId, AdTier.Base, out var baseline);
            result.BaseReady = ReadyValue(baselineStatus);
            if (original == AdTier.Base)
                result.TargetReady = result.BaseReady;
            if (baselineStatus == AdReadiness.Ready)
            {
                result.Unit = baseline;
                result.Actual = AdTier.Base;
                if (original > AdTier.Base)
                    result.FallbackReason = reason;
            }
        }

        /// <summary>只查询已有单元, 无库存时不创建实例.</summary>
        /// <param name="id">候选单元 ID.</param>
        /// <param name="tier">该单元的实际档位.</param>
        /// <param name="unit">查到的单元, 仅 Ready 时已占用.</param>
        /// <returns>实际复核结果.</returns>
        private AdReadiness Reserve(string id, AdTier tier, out AdUnitInventory unit)
        {
            return this._inventory.TryGet(Format, id, out unit) ? this._maintenance.Reserve(unit, tier) : AdReadiness.NotReady;
        }

        /// <summary>平台查询异常时保留未知, 区别于明确失效.</summary>
        /// <param name="status">本次复核结果.</param>
        /// <returns>就绪、未就绪或未知.</returns>
        private static bool? ReadyValue(AdReadiness status)
        {
            return status == AdReadiness.ReadinessError ? (bool?)null : status == AdReadiness.Ready;
        }

        /// <summary>正常关闭启动下一轮, 上探展示失败恢复常规需求, 常规展示失败按当前需求补货.</summary>
        /// <param name="unit">会话刚释放的库存.</param>
        /// <param name="actual">实际占用档位.</param>
        /// <param name="closed">是否正常关闭.</param>
        /// <param name="showId">收到展示确认的原机会键, 未确认时为空.</param>
        internal void EndShow(AdUnitInventory unit, AdTier actual, bool closed, string showId)
        {
            if (this._stopped)
                return;
            if (!closed)
            {
                if (this._probe != null)
                {
                    ResumeNormal("DisplayFailed");
                    return;
                }
                this._maintenance.ScheduleRefill(unit, actual, AdLoadReason.DisplayFailed);
                return;
            }

            // 只有确认展示才记录目标或兜底成功. 先结束本轮, 再给下一轮读取最新的恢复起点.
            if (this._probe != null)
            {
                var outcome = actual == OriginalTarget ? "Displayed" : "NormalFallback";
                if (actual == AdTier.Base)
                    outcome = "Fallback";
                FinishProbe(showId == null ? "Unconfirmed" : outcome);
            }
            Advance(showId, AdLoadReason.Closed);
        }

        /// <summary>撤销旧目标需求, 首轮恢复和正常关闭分别传入不同的触发来源.</summary>
        /// <param name="showId">本次自然关闭的已确认展示键, 其他恢复入口为空.</param>
        /// <param name="reason">实际触发本次备货的业务原因.</param>
        /// <param name="deferPreload">手动入口正在等待发单时, 本方法只完成选档.</param>
        private void Advance(string showId, AdLoadReason reason, bool deferPreload = false)
        {
            if (this._stopped)
                return;
            // 异步等待期间先补基准, 过期的预测由决策层忽略.
            this._ready = !deferPreload;
            this._reason = reason;
            this._maintenance.SetTarget(null, null, null, null, null);
            this._decision.Advance(showId);
            if (this._ready && !Target.HasValue)
                Prepare(reason);
        }

        /// <summary>宿主恢复前台后复核在维护的库存.</summary>
        internal void ReviewInventory()
        {
            ReviewProbe();
            this._maintenance.ReviewInventory();
        }

        /// <summary>使在途预测失效并取消库存任务.</summary>
        internal void Stop()
        {
            this._stopped = true;
            FinishProbe("Stopped");
            this._decision.Stop();
            this._maintenance.Stop();
        }
    }
}
