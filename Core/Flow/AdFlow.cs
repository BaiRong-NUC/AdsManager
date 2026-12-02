using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Routing;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主的广告流程入口. 展示请求和平台加载回调须在同一调度线程上交付.</summary>
    public sealed class AdFlow
    {
        private readonly AdPreloader _preloader;
        private readonly AdPreloadRouter _rewardedRouter;
        private readonly AdShowReservation _rewardedReservation;
        private readonly AdShowFlow _showFlow;

        /// <summary>为当前宿主建立共享库存, 并将预加载和全屏展示连接到注入的平台.</summary>
        /// <param name="config">预加载和展示共用的单元配置.</param>
        /// <param name="loader">按格式和单元 ID 发起加载的平台接口.</param>
        /// <param name="presenter">接收实际展示会话的平台接口.</param>
        /// <param name="isReady">占用库存前复核平台就绪状态的查询.</param>
        public AdFlow(
            AdFlowConfig config,
            IAdLoader loader,
            IAdPresenter presenter,
            Func<AdFormat, string, bool> isReady)
        {
            // 配置缺失时在接收请求前报告, 防止部分流程使用未配置的单元.
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            // 路由、平台加载回调和展示占用共用同一份库存, 关闭后沿同一路由补货.
            this._preloader = new AdPreloader(new AdInventory(), loader);
            this._rewardedRouter = new AdPreloadRouter(this._preloader, config.RewardedRoute);
            this._rewardedReservation = this._rewardedRouter.CreateShowReservation(isReady);
            this._showFlow = new AdShowFlow(presenter);
        }

        /// <summary>请求准备激励广告, 由路由决定本轮是否发起加载及选用哪个单元.</summary>
        /// <returns>发出新的目标加载请求时为 true, 复用在途请求或库存时为 false.</returns>
        public bool TryPreloadRewarded()
        {
            return this._rewardedRouter.TryPreload();
        }

        /// <summary>从当前激励库存申请展示, 将奖励和结束通知交给本次请求的调用方.</summary>
        /// <param name="placement">调用方提供的业务版位标识.</param>
        /// <param name="onReward">平台交付奖励时执行一次的回调, 可为空.</param>
        /// <param name="onClose">请求被拦截或会话结束时执行一次的回调, 可为空.</param>
        /// <returns>平台展示调用正常返回时为 true, 全屏忙、无可用单元或调用失败时为 false.</returns>
        public bool TryShowRewarded(string placement, Action onReward, Action onClose = null)
        {
            return this._showFlow.TryShow(this._rewardedReservation, placement, onReward, onClose);
        }

        /// <summary>将平台加载成功事件交给原单元的库存, 使已就绪的广告可供展示.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId)
        {
            this._preloader.OnAdLoaded(format, adUnitId);
        }

        /// <summary>将平台加载失败事件交回原请求, 由路由决定是否启动兜底.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        public void OnAdLoadFailed(AdFormat format, string adUnitId)
        {
            this._preloader.OnAdLoadFailed(format, adUnitId);
        }
    }
}
