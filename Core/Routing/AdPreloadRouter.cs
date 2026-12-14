using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Routing
{
    /// <summary>按本轮决策和基准分别备货, 候选档位不会进入库存.</summary>
    public sealed class AdPreloadRouter
    {
        private readonly AdPreloader _preloader; // 复核库存并发出实际加载请求的预加载器.
        private readonly AdUnitRoute _route; // 当前格式的档位与单元 ID 映射.
        private readonly AdDecision _decision; // 当前格式的目标档位和后继决策.
        private readonly IScheduler _scheduler; // 宿主共享的重试调度器, 未提供时仅手动加载.
        private AdUnitInventory _retryTarget; // 换档时需清理退避记录的非基准目标单元.
        private bool _ready; // 是否已允许模型发布目标后自动补货.
        private bool _stopped; // 路由是否已退出, 退出后忽略迟到结果.
        internal AdTier? Target => this._decision.Target;
        internal AdDecision Decision => this._decision;
        internal string BaseId => this._route.AdUnitIds[0];

        /// <summary>初始化同格式的决策, 在平台就绪前只进行推理.</summary>
        /// <param name="preloader">按单元去重的加载器.</param>
        /// <param name="route">本格式的单元映射.</param>
        /// <param name="model">本地或异步模型.</param>
        /// <param name="runtime">设备与历史来源.</param>
        /// <param name="scheduler">由宿主持有的调度器, 未注入时不自动重试.</param>
        public AdPreloadRouter(
            AdPreloader preloader,
            AdUnitRoute route,
            AdTierModel model = null,
            IAdDecisionRuntime runtime = null,
            IScheduler scheduler = null)
        {
            this._preloader = preloader ?? throw new ArgumentNullException(nameof(preloader));
            this._route = route ?? throw new ArgumentNullException(nameof(route));
            this._scheduler = scheduler;
            this._decision = new AdDecision(route.Format, route.AdUnitIds.Count, model ?? new AdTierModel(), runtime, OnTargetChanged);
            this._decision.Start();
        }

        /// <summary>绑定展示入口和平台就绪复核.</summary>
        /// <param name="isReady">平台按格式与单元判断就绪.</param>
        /// <returns>只检查本轮目标和基准的展示入口.</returns>
        public AdShowReservation CreateShowReservation(Func<AdFormat, string, bool> isReady)
        {
            return new AdShowReservation(this._preloader.Inventory, this._route, isReady, this);
        }

        /// <summary>SDK 首次就绪时开始补货, 重复通知不重开加载.</summary>
        internal void PreloadOnStartup()
        {
            if (!this._ready)
            {
                TryPreload();
            }
        }

        /// <summary>业务或 SDK 就绪后补齐两个单元. 同一单元只发一次请求.</summary>
        /// <returns>实际发出了新的广告请求时返回 true.</returns>
        public bool TryPreload()
        {
            if (this._stopped)
            {
                return false;
            }
            this._ready = true;
            var target = Target;
            var requested = Ensure(AdTier.Base);
            // 基准可能在 Load 内同步回调并切换目标, 此时新目标由采用回调负责.
            if (target.HasValue && target == Target && target != AdTier.Base)
            {
                requested |= Ensure(target.Value);
            }
            return requested;
        }

        /// <summary>展示结束后采用命中分支, 推理尚未完成时只补基准.</summary>
        internal void Refill()
        {
            if (this._stopped)
            {
                return;
            }
            this._ready = true;
            this._decision.Advance();
            // 异步推理尚未返回时旧轮已结束, 不能等新目标发布后才取消旧任务.
            if (!Target.HasValue)
                ClearTargetRetry();

            // 已采用的目标由 OnTargetChanged 补货. 等候在途目标时独立检查基准.
            if (Target == null || this._decision.WaitingForOutcome)
            {
                Ensure(AdTier.Base);
            }
        }

        /// <summary>退出宿主后停止投递, 即使模型稍后才返回也不会触发平台加载.</summary>
        internal void Stop()
        {
            this._stopped = true;
            this._decision.Stop();

            // 只取消本格式的任务, 共享调度器仍由宿主统一释放.
            ClearTargetRetry();
            if (this._preloader.Inventory.TryGet(this._route.Format, BaseId, out var unit))
                unit.Retry.Reset();
        }

        /// <summary>旧目标离开当前轮次时取消其等待, 基准档始终独立维护.</summary>
        private void ClearTargetRetry()
        {
            this._retryTarget?.Retry.Reset();
            this._retryTarget = null;
        }

        /// <summary>正式采用新目标后复用已就绪库存, 或者补齐缺少的单元.</summary>
        private void OnTargetChanged()
        {
            // 同一目标跨轮复用尚未到期的等待, 换档则立即取消旧目标.
            if (this._retryTarget != null)
            {
                if (Target.HasValue && this._route.AdUnitIds[(int)Target.Value - 1] == this._retryTarget.AdUnitId)
                    this._retryTarget.Retry.BeginRound();
                else
                    ClearTargetRetry();
            }

            // 初始化时模型可能同步发布档位, SDK 就绪前不向平台发单.
            if (!this._ready || this._stopped)
            {
                return;
            }
            TryPreload();
        }

        /// <summary>映射档位并登记真实请求的结果回调, 仅向空闲单元发出请求.</summary>
        /// <param name="tier">本次检查的实际档位.</param>
        /// <returns>本次发起了新请求时返回 true.</returns>
        private bool Ensure(AdTier tier)
        {
            var id = this._route.AdUnitIds[(int)tier - 1];
            var format = this._route.Format;
            var unit = this._preloader.Inventory.GetOrCreate(format, id);
            if (unit.State != AdUnitInventoryState.Idle)
            {
                // 缓存可用可以确定成功分支, 但不能再记录一次加载成功.
                if (tier == Target && unit.State == AdUnitInventoryState.Ready)
                {
                    this._decision.Resolve(true);
                }
                return false;
            }

            // 被退避拦截时不能调用 BeginTargetRetry, 否则关闭兜底广告时会丢失原失败分支.
            if (unit.Retry.Blocked)
            {
                if (unit.Retry.Disabled && tier == Target)
                    this._decision.Resolve(false);
                return false;
            }

            // 将发单时的决策随请求一起保留, 迟到回调仍归到实际请求的单元.
            var selected = Target;
            if (tier == selected)
            {
                this._decision.BeginTargetRetry();
            }
            try
            {
                return this._preloader.TryPreload(format, id, (success, reason) =>
                {
                    if (this._stopped)
                    {
                        return;
                    }

                    // 在反馈决策层前先建立退避, 防止同步采用新目标时重复发单.
                    if (!success)
                        ScheduleRetry(unit, tier);

                    // 只让当前目标推进决策, 独立补基准的结果不能替代目标的成败.
                    AdsLog.Info($"加载反馈, format={format}, target={selected}, tier={tier}, id={id}, success={success}, reason={reason}.");
                    this._decision.RecordLoad(selected, tier, success, reason);
                    if (tier == Target)
                    {
                        this._decision.Resolve(success);
                        if (!Target.HasValue)
                            ClearTargetRetry();
                    }
                });
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"单元发单中断, format={format}, id={id}, 继续检查其他档位. {exception}");
                return false;
            }
        }

        /// <summary>在失败的单元上安排退避, 只保留仍需要的非基准目标.</summary>
        /// <param name="unit">收到实际失败结果的库存.</param>
        /// <param name="tier">失败单元对应的档位.</param>
        private void ScheduleRetry(AdUnitInventory unit, AdTier tier)
        {
            if (this._scheduler == null || unit.Retry.Disabled || !Needs(tier))
                return;

            // 基准档在换档后仍需补货, 只跟踪需要在换档时取消的目标.
            if (tier != AdTier.Base)
                this._retryTarget = unit;

            // 到期重新走原加载入口, 再次检查当前目标和库存并绑定新的结果回调.
            unit.Retry.Schedule(this._scheduler, unit, tier == AdTier.Base, () =>
            {
                if (Needs(tier))
                    Ensure(tier);
            });
        }

        /// <summary>基准常备, 其他档位仅在仍是当前目标时允许补货.</summary>
        /// <param name="tier">待复核的实际请求档位.</param>
        /// <returns>路由仍启用且需要该档时返回 true.</returns>
        private bool Needs(AdTier tier)
        {
            return !this._stopped && this._ready && (tier == AdTier.Base || tier == Target);
        }
    }
}
