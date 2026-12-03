using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow
{
    /// <summary>一次平台展示的参数和回调入口. 每次展示创建新实例, 即使两次使用同一个 Ad Unit.</summary>
    public sealed class AdShowSession
    {
        private readonly AdUnitInventory _unit;
        private readonly AdPreloadRouter _preloadRouter;
        private Action _onReward;
        private Action _onClose;
        private bool _displayed;
        private bool _paid;
        private readonly AdTier? _selected;
        private readonly AdTier _actual;

        public AdFormat Format => this._unit.Format;
        public string AdUnitId => this._unit.AdUnitId;
        public string Placement { get; }
        internal bool IsFinished { get; private set; }

        /// <summary>在调用平台之前绑定本次占用的单元、业务版位和奖励处理.</summary>
        /// <param name="unit">本次实际选中并已占用的单元.</param>
        /// <param name="placement">触发本次展示的业务版位.</param>
        /// <param name="onReward">激励广告收到奖励后执行一次的业务操作, 可为空.</param>
        /// <param name="onClose">取得库存的会话结束时执行的业务操作, 可为空.</param>
        /// <param name="preloadRouter">本次展示所属的路由, 关闭后按其选档规则补充库存.</param>
        /// <param name="selected">本次占用前已采用的目标, 首轮推理中为 null.</param>
        internal AdShowSession(AdUnitInventory unit, string placement, Action onReward, Action onClose,
            AdPreloadRouter preloadRouter, AdTier? selected)
        {
            // 后续回调始终使用本次绑定的数据, 包括在 Show 内同步到达的回调.
            this._unit = unit;
            this._preloadRouter = preloadRouter;
            this._selected = selected;
            this._actual = unit.AdUnitId == preloadRouter.BaseId ? AdTier.Base : selected ?? throw new InvalidOperationException("占用非基准单元时缺少决策档位.");
            Placement = placement;
            this._onReward = onReward;
            this._onClose = onClose;
        }

        /// <summary>记录本次实际展示的单元, 与游戏收到奖励的时间独立.</summary>
        public void OnDisplayed()
        {
            if (this._displayed)
            {
                return;
            }
            this._displayed = true;
            this._preloadRouter.Decision.RecordDisplay(this._selected, this._actual);
            AdsLog.Info($"展示反馈, format={Format}, target={this._selected}, tier={this._actual}, id={AdUnitId}, placement={Placement}.");
        }

        /// <summary>将收益归到原展示, 关闭前后均只接收一次.</summary>
        /// <param name="usd">平台回报的单次美元收入.</param>
        /// <param name="network">胜出渠道.</param>
        /// <param name="precision">平台收入精度.</param>
        public void OnRevenuePaid(double usd, string network, string precision)
        {
            if (this._paid || usd < 0 || double.IsNaN(usd) || double.IsInfinity(usd))
            {
                return;
            }
            this._paid = true;
            this._preloadRouter.Decision.RecordRevenue(this._selected, this._actual, AdUnitId, Placement, usd, network, precision);
            AdsLog.Info($"展示收益, format={Format}, target={this._selected}, tier={this._actual}, id={AdUnitId}, placement={Placement}, USD={usd}, eCPM={usd * 1000}, network={network}, precision={precision}.");
        }

        /// <summary>平台确认本次激励达成后交付一次奖励, 继续持有全屏展示权直到关闭或失败.</summary>
        public void OnRewardReceived()
        {
            // 只向仍在进行的激励广告会话交付奖励事件.
            if (IsFinished || Format != AdFormat.REWARDED)
            {
                return;
            }

            // 先取走回调, 即使调用方处理期间再次收到奖励事件也只执行一次.
            var reward = this._onReward;
            this._onReward = null;
            try
            {
                reward?.Invoke();
            }
            catch (Exception exception)
            {
                // 记录调用方的回调异常, 会话继续等待平台报告关闭或展示失败.
                AdsLog.Error($"奖励处理异常, format={Format}, adUnitId={AdUnitId}, placement={Placement}. {exception}");
            }
        }

        /// <summary>平台首次报告关闭时释放展示占用, 再尝试预加载同格式的下一条广告.</summary>
        public void OnAdClosed()
        {
            // 在通知游戏之前采用下一轮目标, 使回调中重入的预加载也遵守最新决策.
            Finish(refill: true);
        }

        /// <summary>平台报告无法展示时记录失败并释放本次占用.</summary>
        public void OnAdDisplayFailed()
        {
            // 仅首次终态回调能释放占用, 迟到的失败不能影响下一轮使用相同单元的展示.
            // 先调用Finish()清理资源
            if (Finish())
            {
                AdsLog.Warn($"平台报告展示失败, format={Format}, adUnitId={AdUnitId}, placement={Placement}, 已释放展示占用.");
            }
        }

        /// <summary>在关闭、展示失败或平台调用抛错时结束会话, 释放全屏展示权供后续请求使用.</summary>
        /// <param name="refill">正常关闭时按决策补货.</param>
        /// <returns>首次结束并释放本次库存时返回 true.</returns>
        internal bool Finish(bool refill = false)
        {
            // 同一终态可被多次报告, 只允许原会话首次结束时修改库存.
            if (IsFinished)
            {
                return false;
            }

            // 在同一调度线程上释放库存和全屏展示权, 清除尚未交付的奖励回调.
            this._unit.ReleaseAfterShow();
            IsFinished = true;
            this._onReward = null;
            // 会话已结束, 此时通知调用方, 允许其在关闭回调中再次申请展示.
            var close = this._onClose;
            this._onClose = null;
            if (refill)
            {
                this._preloadRouter.Refill();
            }
            NotifyClosed(close, Placement);
            return true;
        }

        /// <summary>通知调用方本次展示请求已结束, 捕获回调异常以便后续流程继续执行.</summary>
        /// <param name="close">请求被拦截或会话结束时的业务回调.</param>
        /// <param name="placement">触发本次请求的业务版位.</param>
        internal static void NotifyClosed(Action close, string placement)
        {
            try
            {
                // close回调,通知业务层展示已结束
                close?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"展示结束回调异常, placement={placement}. {exception}");
            }
        }
    }
}
