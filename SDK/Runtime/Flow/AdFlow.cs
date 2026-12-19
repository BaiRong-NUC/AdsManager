using System;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Flow.Sampling;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主的广告流程入口. 展示请求和平台加载回调须在同一调度线程上交付.</summary>
    public sealed class AdFlow : IDisposable
    {
        private readonly AdPreloader _preloader; // 两种格式共用的加载与结果分发入口.
        private readonly AdPreloadFlow _rewarded; // 激励备货与展示选择.
        private readonly AdPreloadFlow _interstitial; // 插屏备货与展示选择.
        private readonly AdShowFlow _showFlow; // 跨格式共享的全屏展示与互斥流程.
        private bool _disposed; // 退出后不再接收迟到的加载回调.

        /// <summary>为当前宿主建立共享库存, 并将预加载和全屏展示连接到注入的平台.</summary>
        /// <param name="config">预加载和展示共用的单元配置.</param>
        /// <param name="loader">按格式和单元 ID 发起加载的平台接口.</param>
        /// <param name="presenter">接收实际展示会话的平台接口.</param>
        /// <param name="isReady">占用库存前复核平台就绪状态的查询.</param>
        /// <param name="model">按格式输入预测美元 eCPM, 不可用时优先采用同格式最近已结算价.</param>
        /// <param name="scheduler">宿主管理的延迟调度器, 未提供时保留手动预加载行为.</param>
        /// <param name="tracker">当前运行周期两种格式共用的可选采集器.</param>
        public AdFlow(
            AdFlowConfig config,
            IAdLoader loader,
            IAdPresenter presenter,
            Func<AdFormat, string, bool> isReady,
            AdTierModel model = null,
            IScheduler scheduler = null,
            AdTracker tracker = null)
        {
            // 配置缺失时在接收请求前报告, 防止部分流程使用未配置的单元.
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            // 平台加载回调和展示占用共用同一份库存.
            this._preloader = new AdPreloader(new AdInventory(), loader, tracker, scheduler);
            // 先绑定样本入口, 创建备货流程时可能立即完成第一次选档.
            var events = this._preloader.Events;
            if (events != null)
            {
                events.StrategyOptions = config.Diagnostics;
                events.LocalModelVersion = config.LocalModelVersion;
                if (tracker?.NeedsSnapshots == true)
                    events.Capture = new AdSampleCapture(config, this._preloader.Inventory, tracker).Capture;
            }
            this._showFlow = new AdShowFlow(presenter, this._preloader.Events);

            // 各格式独立选档, 只为已启用的格式建立流程.
            if (config.Rewarded != null)
                this._rewarded = new AdPreloadFlow(this._preloader, config.Rewarded, isReady, model, scheduler, config);
            if (config.Interstitial != null)
                this._interstitial = new AdPreloadFlow(this._preloader, config.Interstitial, isReady, model, scheduler, config);
        }

        /// <summary>平台 SDK 就绪时, 分别启动已配置格式的首轮预加载. 重复通知只处理一次.</summary>
        public void PreloadOnSdkReady()
        {
            // 各启用格式独立检查初始需求和加载异常.
            this._rewarded?.PreloadOnStartup();
            this._interstitial?.PreloadOnStartup();
        }

        /// <summary>恢复前台时复核两种格式, 跳过全屏展示引起的焦点切换.</summary>
        public void OnForeground()
        {
            if (this._showFlow.IsFullScreenBusy)
                return;

            // 两种格式各自维护基准和目标, 不干扰已经开始的退避.
            this._rewarded?.ReviewInventory();
            this._interstitial?.ReviewInventory();
        }

        /// <summary>仅在宿主展示前检查已启用格式的当前库存和共享全屏权.</summary>
        /// <param name="format">需要预览的全屏广告格式.</param>
        /// <returns>该格式有可用库存且全屏空闲时为真.</returns>
        internal bool IsReady(AdFormat format) => !this._disposed && this._showFlow.IsReady(PreloadFor(format));

        /// <summary>让尚未迁移的游戏广告参与跨格式互斥.</summary>
        /// <returns>流程可接受本次外部占用时返回释放凭据, 否则为空.</returns>
        internal IDisposable AcquireExternalFullScreen() => this._disposed ? null : this._showFlow.AcquireExternalFullScreen();

        /// <summary>按已冻结的单元配置定位备货流程, 未配置的格式不参与平台订阅.</summary>
        /// <param name="format">待查询的广告格式.</param>
        /// <returns>此格式实际创建的备货流程, 停用或不支持时为空.</returns>
        private AdPreloadFlow PreloadFor(AdFormat format) => format switch
        {
            AdFormat.INTER => this._interstitial,
            AdFormat.REWARDED => this._rewarded,
            _ => null
        };

        /// <summary>请求准备激励广告, 检查基准和当前目标的缺口.</summary>
        /// <returns>发出新的目标加载请求时为 true, 复用在途请求或库存时为 false.</returns>
        public bool TryPreloadRewarded()
        {
            return this._rewarded?.TryPreload() == true;
        }

        /// <summary>预加载插屏单元或复用已有库存.</summary>
        /// <returns>此次实际发起插屏加载时为 true.</returns>
        public bool TryPreloadInterstitial()
        {
            return this._interstitial?.TryPreload() == true;
        }

        /// <summary>MAX 仅为本次初始化实际启用的格式绑定静态事件.</summary>
        /// <param name="format">待绑定的广告格式.</param>
        /// <returns>存在对应的备货流程时为真.</returns>
        internal bool HandlesFormat(AdFormat format) => PreloadFor(format) != null;

        /// <summary>按格式与单元隔离游戏的其他 MAX 回调, 收益迟到时库存仍有登记.</summary>
        /// <param name="format">MAX 事件所属格式.</param>
        /// <param name="id">平台回传的单元标识.</param>
        /// <returns>当前运行周期实际登记过该单元且流程仍有效时为真.</returns>
        internal bool OwnsUnit(AdFormat format, string id) =>
            !this._disposed && this._preloader.Inventory.TryGet(format, id, out _);

#if UNITY_5_3_OR_NEWER
        /// <summary>平台初始化期间记录有效点击, 不进入库存选择或占用全屏展示权.</summary>
        /// <param name="format">本次请求的广告格式.</param>
        /// <param name="placement">游戏传入的有效业务版位.</param>
        /// <param name="context">本次请求时的对局快照.</param>
        internal void RejectDuringStartup(AdFormat format, string placement, AdShowContext? context)
        {
            // 已停用的格式沿用原有拒绝分类. 已完成首轮选档的格式保留当时的决策来源.
            var preload = PreloadFor(format);
            var reason = preload == null ? AdRejectReason.FormatDisabled : AdRejectReason.SdkNotReady;
            this._preloader.Events?.Request(format, placement, preload?.Origin, preload?.OriginalTarget, context)
                .Reject(reason);
        }
#endif

        /// <summary>申请全屏展示权并展示已就绪的插屏.</summary>
        /// <param name="placement">游戏业务版位.</param>
        /// <param name="onClose">本次点击结束时通知调用方, 可为空.</param>
        /// <returns>成功发起插屏展示时为 true.</returns>
        /// <param name="context">本次请求的关卡和对局快照.</param>
        public bool TryShowInterstitial(string placement, Action onClose = null, AdShowContext? context = null)
        {
            // 插屏停用时立即结束本次请求.
            if (this._interstitial == null)
            {
                this._preloader.Events?.Request(AdFormat.INTER, placement, context: context).Reject(AdRejectReason.FormatDisabled);
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            return this._showFlow.TryShow(this._interstitial, placement, null, onClose, context);
        }

        /// <summary>从当前激励库存申请展示, 将奖励和结束通知交给本次请求的调用方.</summary>
        /// <param name="placement">调用方提供的业务版位标识.</param>
        /// <param name="onReward">平台交付奖励时执行一次的回调, 可为空.</param>
        /// <param name="onClose">请求被拦截或会话结束时执行一次的回调, 可为空.</param>
        /// <returns>平台展示调用正常返回时为 true, 全屏忙、无可用单元或调用失败时为 false.</returns>
        /// <param name="context">本次请求的关卡和对局快照.</param>
        public bool TryShowRewarded(string placement, Action onReward, Action onClose = null, AdShowContext? context = null)
        {
            // 激励停用时立即结束本次请求, 奖励只在平台确认后交付.
            if (this._rewarded == null)
            {
                this._preloader.Events?.Request(AdFormat.REWARDED, placement, context: context).Reject(AdRejectReason.FormatDisabled);
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            return this._showFlow.TryShow(this._rewarded, placement, onReward, onClose, context);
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

        /// <summary>将加载成功回调交给库存, 核验格式、单元和平台可回传的请求标识.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">广告单元.</param>
        /// <param name="loadId">平台回传的原始加载标识, MAX 回调缺少该字段时为空.</param>
        /// <param name="info">本次回调的渠道信息.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId, string loadId = null, AdPlatformInfo info = default)
        {
            if (!this._disposed)
                this._preloader.OnAdLoaded(format, adUnitId, loadId, info);
        }

        /// <summary>将平台加载失败事件交回原请求, 由决策层记录失败并准备对应的后继.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="reason">平台报告的失败详情.</param>
        /// <param name="canRetry">平台确认单元配置不可用时传入 false.</param>
        /// <param name="errorCode">平台返回的可选错误码.</param>
        /// <param name="loadId">支持请求关联的平台回传发单时的标识.</param>
        /// <param name="info">本次失败的渠道响应.</param>
        public void OnAdLoadFailed(AdFormat format, string adUnitId, string reason = null,
            bool canRetry = true, int? errorCode = null, string loadId = null, AdPlatformInfo info = default)
        {
            if (!this._disposed)
                this._preloader.OnAdLoadFailed(format, adUnitId, reason, canRetry, errorCode, loadId, info);
        }

        /// <summary>停止各格式的备货流程, 使迟到推理无法请求广告.</summary>
        public void Dispose()
        {
            this._disposed = true;
            this._rewarded?.Stop();
            this._interstitial?.Stop();
        }
    }
}
