using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Routing
{
    /// <summary>按本轮决策和基准分别备货, 候选档位不会进入库存.</summary>
    public sealed class AdPreloadRouter
    {
        private readonly AdPreloader _preloader;
        private readonly AdUnitRoute _route;
        private readonly AdDecision _decision;
        private bool _ready;
        private bool _stopped;
        internal AdTier? Target => this._decision.Target;
        internal AdDecision Decision => this._decision;
        internal string BaseId => this._route.AdUnitIds[0];

        /// <summary>初始化同格式的决策, 在平台就绪前只进行推理.</summary>
        /// <param name="preloader">按单元去重的加载器.</param>
        /// <param name="route">本格式的单元映射.</param>
        /// <param name="model">本地或异步模型.</param>
        /// <param name="runtime">设备与历史来源.</param>
        public AdPreloadRouter(AdPreloader preloader, AdUnitRoute route, AdTierModel model = null, IAdDecisionRuntime runtime = null)
        {
            this._preloader = preloader ?? throw new ArgumentNullException(nameof(preloader));
            this._route = route ?? throw new ArgumentNullException(nameof(route));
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
        }

        /// <summary>正式采用新目标后复用已就绪库存, 或者补齐缺少的单元.</summary>
        private void OnTargetChanged()
        {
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
            if (this._preloader.Inventory.TryGet(format, id, out var unit) && unit.State != AdUnitInventoryState.Idle)
            {
                // 缓存可用可以确定成功分支, 但不能再记录一次加载成功.
                if (tier == Target && unit.State == AdUnitInventoryState.Ready)
                {
                    this._decision.Resolve(true);
                }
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
                    AdsLog.Info($"加载反馈, format={format}, target={selected}, tier={tier}, id={id}, success={success}, reason={reason}.");
                    this._decision.RecordLoad(selected, tier, success, reason);
                    if (tier == Target)
                    {
                        this._decision.Resolve(success);
                    }
                });
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"单元发单中断, format={format}, id={id}, 继续检查其他档位. {exception}");
                return false;
            }
        }
    }
}
