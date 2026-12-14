using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Flow.Sampling;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Inventory.Reservation;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主的广告流程入口. 展示请求和平台加载回调须在同一调度线程上交付.</summary>
    public sealed class AdFlow : IDisposable
    {
        private readonly AdPreloader _preloader; // 两种格式共用的加载与结果分发入口.
        private readonly AdPreloadRouter _rewardedRouter; // 激励广告的预加载和重试路由.
        private readonly AdShowReservation _rewardedReservation; // 激励广告展示前的库存占用入口.
        private readonly AdPreloadRouter _interstitialRouter; // 插屏广告的预加载和重试路由.
        private readonly AdShowReservation _interstitialReservation; // 插屏广告展示前的库存占用入口.
        private readonly AdShowFlow _showFlow; // 跨格式共享的全屏展示与互斥流程.
        private bool _disposed; // 退出后不再接收迟到的加载回调.

        /// <summary>为当前宿主建立共享库存, 并将预加载和全屏展示连接到注入的平台.</summary>
        /// <param name="config">预加载和展示共用的单元配置.</param>
        /// <param name="loader">按格式和单元 ID 发起加载的平台接口.</param>
        /// <param name="presenter">接收实际展示会话的平台接口.</param>
        /// <param name="isReady">占用库存前复核平台就绪状态的查询.</param>
        /// <param name="model">两种格式共用的模型实现, 各自持有独立历史.</param>
        /// <param name="runtime">设备与持久化历史来源.</param>
        /// <param name="scheduler">宿主管理的延迟调度器, 未提供时保留手动预加载行为.</param>
        /// <param name="tracker">当前运行周期两种格式共用的可选采集器.</param>
        public AdFlow(
            AdFlowConfig config,
            IAdLoader loader,
            IAdPresenter presenter,
            Func<AdFormat, string, bool> isReady,
            AdTierModel model = null,
            IAdDecisionRuntime runtime = null,
            IScheduler scheduler = null,
            AdTracker tracker = null)
        {
            // 配置缺失时在接收请求前报告, 防止部分流程使用未配置的单元.
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            // 路由、平台加载回调和展示占用共用同一份库存, 关闭后沿同一路由补货.
            this._preloader = new AdPreloader(new AdInventory(), loader, tracker, scheduler);
            // 先绑定样本入口, 路由构造时可能立即完成第一次选档.
            var events = this._preloader.Events;
            if (events != null)
                events.Capture = new AdSampleCapture(config, this._preloader.Inventory, tracker, events.Elapsed).Capture;
            this._showFlow = new AdShowFlow(presenter, this._preloader.Events);

            // 各格式独立绑定到共享库存, 仅为启用的格式创建加载和展示入口.
            if (config.RewardedRoute != null)
            {
                this._rewardedRouter = new AdPreloadRouter(this._preloader, config.RewardedRoute, model, runtime, scheduler, config.Statistics);
                this._rewardedReservation = this._rewardedRouter.CreateShowReservation(isReady);
            }

            if (config.InterstitialRoute != null)
            {
                this._interstitialRouter = new AdPreloadRouter(this._preloader, config.InterstitialRoute, model, runtime, scheduler, config.Statistics);
                this._interstitialReservation = this._interstitialRouter.CreateShowReservation(isReady);
            }
        }

        /// <summary>平台 SDK 就绪时, 分别启动已配置格式的首轮预加载. 重复通知只处理一次.</summary>
        public void PreloadOnSdkReady()
        {
            // 仅启用的格式拥有路由, 各路由自行处理本格式的启动档位和加载异常.
            this._rewardedRouter?.PreloadOnStartup();
            this._interstitialRouter?.PreloadOnStartup();
        }

        /// <summary>恢复前台时复核两种格式, 跳过全屏展示引起的焦点切换.</summary>
        public void OnForeground()
        {
            if (this._showFlow.IsFullScreenBusy)
                return;

            // 两种格式各自维护基准和目标, 不干扰已经开始的退避.
            this._rewardedRouter?.ReviewInventory();
            this._interstitialRouter?.ReviewInventory();
        }

        /// <summary>请求准备激励广告, 由路由决定本轮是否发起加载及选用哪个单元.</summary>
        /// <returns>发出新的目标加载请求时为 true, 复用在途请求或库存时为 false.</returns>
        public bool TryPreloadRewarded()
        {
            return this._rewardedRouter?.TryPreload() == true;
        }

        /// <summary>按插屏路由预加载目标或复用已有库存.</summary>
        /// <returns>此次实际发起插屏加载时为 true.</returns>
        public bool TryPreloadInterstitial()
        {
            return this._interstitialRouter?.TryPreload() == true;
        }

        /// <summary>申请全屏展示权并展示已就绪的插屏.</summary>
        /// <param name="placement">游戏业务版位.</param>
        /// <param name="onClose">本次点击结束时通知调用方, 可为空.</param>
        /// <returns>成功发起插屏展示时为 true.</returns>
        public bool TryShowInterstitial(string placement, Action onClose = null)
        {
            // 插屏停用时立即结束本次请求.
            if (this._interstitialReservation == null)
            {
                this._preloader.Events?.Request(AdFormat.INTER, placement).Reject(AdRejectReason.FormatDisabled);
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            return this._showFlow.TryShow(this._interstitialReservation, placement, null, onClose);
        }

        /// <summary>从当前激励库存申请展示, 将奖励和结束通知交给本次请求的调用方.</summary>
        /// <param name="placement">调用方提供的业务版位标识.</param>
        /// <param name="onReward">平台交付奖励时执行一次的回调, 可为空.</param>
        /// <param name="onClose">请求被拦截或会话结束时执行一次的回调, 可为空.</param>
        /// <returns>平台展示调用正常返回时为 true, 全屏忙、无可用单元或调用失败时为 false.</returns>
        public bool TryShowRewarded(string placement, Action onReward, Action onClose = null)
        {
            // 激励停用时立即结束本次请求, 奖励只在平台确认后交付.
            if (this._rewardedReservation == null)
            {
                this._preloader.Events?.Request(AdFormat.REWARDED, placement).Reject(AdRejectReason.FormatDisabled);
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            return this._showFlow.TryShow(this._rewardedReservation, placement, onReward, onClose);
        }

        /// <summary>单独记录无法归属的有效收入, 不影响任何展示和选档.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="unit">回调单元.</param>
        /// <param name="usd">美元收入.</param>
        /// <param name="network">渠道.</param>
        /// <param name="precision">精度.</param>
        public void OnUnmatchedRevenue(AdFormat format, string unit, double usd, string network, string precision)
        {
            if (!this._disposed && usd >= 0 && !double.IsInfinity(usd))
                this._preloader.Events?.Unmatched(format, unit, usd, network, precision);
        }

        /// <summary>将平台加载成功事件交给原单元的库存, 使已就绪的广告可供展示.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId)
        {
            OnAdLoaded(format, adUnitId, null);
        }

        /// <summary>将带原始请求标识的成功回调交给库存校验.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">广告单元.</param>
        /// <param name="loadId">发单时的标识, 旧平台传空.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId, string loadId)
        {
            if (!this._disposed)
                this._preloader.OnAdLoaded(format, adUnitId, loadId);
        }

        /// <summary>将平台加载失败事件交回原请求, 由决策层记录失败并准备对应的后继.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="reason">平台报告的失败详情.</param>
        /// <param name="canRetry">平台确认单元配置不可用时传入 false.</param>
        /// <param name="errorCode">平台返回的可选错误码.</param>
        /// <param name="loadId">支持请求关联的平台回传发单时的标识.</param>
        public void OnAdLoadFailed(AdFormat format, string adUnitId, string reason = null,
            bool canRetry = true, int? errorCode = null, string loadId = null)
        {
            if (!this._disposed)
                this._preloader.OnAdLoadFailed(format, adUnitId, reason, canRetry, errorCode, loadId);
        }

        /// <summary>停止已退出会话的路由, 使迟到推理无法请求广告.</summary>
        public void Dispose()
        {
            this._disposed = true;
            this._rewardedRouter?.Stop();
            this._interstitialRouter?.Stop();
        }
    }
}
