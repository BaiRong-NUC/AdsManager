using System;
using LSFramework.Ads.Contracts;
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
        internal AdShowSession(AdUnitInventory unit, string placement, Action onReward, Action onClose,
            AdPreloadRouter preloadRouter)
        {
            // 后续回调始终使用本次绑定的数据, 包括在 Show 内同步到达的回调.
            this._unit = unit;
            this._preloadRouter = preloadRouter;
            Placement = placement;
            this._onReward = onReward;
            this._onClose = onClose;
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
            // 先释放库存和全屏权. 已结束会话的迟到关闭不能为下一轮再次请求广告.
            if (!Finish())
            {
                return;
            }

            // 告知路由刚用掉的单元, 使目标关闭时即使留有就绪兜底也能补充目标.
            try
            {
                this._preloadRouter.TryPreload(AdUnitId);
            }
            catch (Exception exception)
            {
                // 平台加载异常时预加载器已恢复库存, 后续入口仍可重试. 本次关闭已处理完毕.
                AdsLog.Warn(
                    $"关闭后预加载失败, format={Format}, adUnitId={AdUnitId}, placement={Placement}, 展示占用已释放. {exception}");
            }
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
        /// <returns>首次结束并释放本次库存时返回 true.</returns>
        internal bool Finish()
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
