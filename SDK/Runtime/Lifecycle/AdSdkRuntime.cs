using System;
using System.Collections.Generic;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Banner;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Lifecycle
{
    /// <summary>按固定帧顺序编排 Firebase、Adjust、MAX 与全屏预加载, 并维护统一状态快照.</summary>
    public sealed class AdSdkRuntime : IDisposable
    {
        private readonly AdFlow _flow; // 本次运行创建的广告流程, 在 MAX 就绪前仅用于记录启动中的拒绝.
        private readonly IDisposable _platform; // 可选的全屏平台资源, 退出时随运行时一起释放.
        private readonly FirebaseBootstrap _firebase; // Firebase 依赖检查、基础配置与 Remote Config.
        private readonly FirebaseEventSink _firebaseEvents; // 仅默认出口在本次运行内暂存已获授权的首轮决策.
        private readonly AttributionBootstrap _attribution; // 归因初始化、首次归因去重与属性映射.
        private readonly MaxSdkLifecycle _max; // MAX 初始化或复用与环境快照.
        private readonly IFrameScheduler _frameScheduler; // 推进 +0/+5/+10 和就绪后 +5 帧步骤.
        private readonly Action<AdSdkState> _onStateChanged; // 宿主提供的可选初始化状态回调.
        private AdSdkState _state; // 构造完成时建立初始快照, 随后保存最近一次发布给宿主的状态.
        private AdFlow _activeFlow; // MAX 就绪并到达预加载帧后开放给展示和预览的流程.
        private bool _started; // 防止重复执行初始化帧步骤.
        private bool _preloadScheduled; // 防止 MAX 重复通知导致多次安排首轮预加载.
        private bool _disposed; // 退出后不再安排步骤或处理迟到回调.

        /// <summary>当前初始化与平台就绪状态快照.</summary>
        public AdSdkState State => this._state;

        /// <summary>初始化受理后立即存在的流程, 仅用于记录 MAX 就绪前的展示机会.</summary>
        internal AdFlow PendingFlow => this._flow;

        /// <summary>MAX 就绪并到达预加载帧后开放给游戏入口的流程.</summary>
        internal AdFlow ActiveFlow => this._activeFlow;

        /// <summary>已启用的单 Banner, 独立于全屏展示状态.</summary>
        internal BannerFlow Banner { get; }

        /// <summary>绑定冻结配置、广告流程与各平台适配器, 不在此阶段调用任何第三方初始化.</summary>
        /// <param name="config">宿主启动配置, 运行时复制其中平台配置后冻结使用.</param>
        /// <param name="flow">本次运行的广告流程, 在 MAX 就绪前不开放展示.</param>
        /// <param name="platform">可选的全屏平台资源, 由运行时统一释放.</param>
        /// <param name="maxPlatform">本次初始化使用的 MAX 平台契约.</param>
        /// <param name="firebasePlatform">Firebase 平台适配器.</param>
        /// <param name="attributionPlatform">归因平台适配器.</param>
        /// <param name="frameScheduler">按帧推进初始化步骤的调度器.</param>
        /// <param name="timeoutScheduler">可选的主线程调度器, 用于依赖检查、Remote Config、MAX 超时和 Banner 网络重试.</param>
        /// <param name="keyValueStore">首次版本等本地键值的存储.</param>
        /// <param name="bannerPlatform">独立 Banner 视图的底层实现.</param>
        /// <param name="adSink">本次运行唯一的广告出口, 可同时接收 Banner 收入.</param>
        /// <param name="attributionEventLogger">可选的 Firebase 事件写入方法, 用于 ls_adjust_callback.</param>
        internal AdSdkRuntime(
            AdsConfig config,
            AdFlow flow,
            IDisposable platform,
            IMaxSdkPlatform maxPlatform,
            IFirebasePlatform firebasePlatform,
            IAttributionPlatform attributionPlatform,
            IFrameScheduler frameScheduler,
            IScheduler timeoutScheduler,
            IAdKeyValueStore keyValueStore,
            IBannerPlatform bannerPlatform,
            IAdEventSink adSink,
            Action<string, IReadOnlyDictionary<string, object>> attributionEventLogger = null)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            if (flow == null)
                throw new ArgumentNullException(nameof(flow));
            if (firebasePlatform == null)
                throw new ArgumentNullException(nameof(firebasePlatform));
            if (attributionPlatform == null)
                throw new ArgumentNullException(nameof(attributionPlatform));
            if (frameScheduler == null)
                throw new ArgumentNullException(nameof(frameScheduler));
            if (keyValueStore == null)
                throw new ArgumentNullException(nameof(keyValueStore));

            this._flow = flow;
            this._platform = platform;
            this._frameScheduler = frameScheduler;
            this._onStateChanged = config.OnStateChanged;

            // 自定义接收器独立决定投递时机. 只有 SDK 自建的 Firebase 出口等待本次初始化通知.
            if (config.Tracking.Sink == null)
            {
                this._firebaseEvents = adSink as FirebaseEventSink;
                this._firebaseEvents?.WaitForFirebase(config.Tracking);
            }

            // 克隆平台配置, 初始化开始后宿主再改原对象不会影响本次状态机.
            var firebaseConfig = config.Firebase?.Clone() ?? new FirebaseConfig();
            var attributionConfig = config.Attribution?.Clone() ?? new AttributionConfig();

            this._firebase = new FirebaseBootstrap(firebasePlatform, keyValueStore, firebaseConfig, timeoutScheduler);
            // 归因事件与 Firebase 事件共用同一就绪条件, 未就绪时丢弃且不补发.
            Action<string, IReadOnlyDictionary<string, object>> logAttributionEvent = null;
            if (attributionEventLogger != null)
            {
                logAttributionEvent = (name, parameters) =>
                {
                    if (this._firebase.IsReady)
                        attributionEventLogger(name, parameters);
                };
            }
            this._attribution = new AttributionBootstrap(
                attributionPlatform,
                attributionConfig,
                (name, value) => this._firebase.SetUserProperty(name, value),
                logAttributionEvent,
                keyValueStore,
                () => config.Tracking.CanSend?.Invoke() == true);
            this._max = new MaxSdkLifecycle(maxPlatform, config.MaxInitializationTimeout, timeoutScheduler);

            // Banner 只验证自己的单元和尺寸. 错误配置不干扰全屏和其他平台初始化.
            var banner = config.Banner;
            if (banner != null && !string.IsNullOrWhiteSpace(banner.AdUnitId))
            {
                if (banner.IsValid)
                    Banner = new BannerFlow(banner, bannerPlatform, adSink as IBannerRevenueSink, timeoutScheduler);
                else
                    AdsLog.Warn($"Banner 位置、尺寸或颜色无效, id={banner.AdUnitId}, 仅停用 Banner.");
            }

            this._firebase.Changed += this.OnFirebaseChanged;
            this._attribution.Changed += this.OnAttributionChanged;
            this._max.Changed += this.OnMaxChanged;
            this._state = this.BuildState();
        }

        /// <summary>将已映射的业务动作交给本次归因运行时.</summary>
        /// <param name="name">业务事件名.</param>
        /// <param name="value">业务值.</param>
        /// <returns>首次成功投递时为真.</returns>
        internal bool TrackAttributionEvent(string name, int value) => !this._disposed && this._attribution.TrackEvent(name, value);

        /// <summary>执行 0 帧 Firebase 发起, 并按 5 帧间隔依次排定 Adjust 与 MAX.</summary>
        public void Start()
        {
            if (this._disposed || this._started)
                return;
            this._started = true;

            // 0 帧只发起依赖检查, 不等待结果, 后续 Adjust 与 MAX 帧步骤独立推进.
            this._firebase.Start();
            if (this._disposed)
                return;

            // +5 帧启动 Adjust, 无论 Firebase 成败都按固定节奏推进.
            this.ScheduleFrames(5, this.StartAttribution, "Adjust");
        }

        /// <summary>初始化 Adjust 后再等待 5 帧启动 MAX, 累计为相对初始化起点的第 10 帧.</summary>
        private void StartAttribution()
        {
            if (this._disposed)
                return;

            try
            {
                this._attribution.Start();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"Adjust 初始化步骤异常, 继续安排 MAX. {exception}");
            }
            if (this._disposed)
                return;

            // Adjust 配置缺失或初始化失败不阻塞 MAX, 仍保持累计 +10 帧节奏.
            this.ScheduleFrames(5, this.StartMax, "MAX");
        }

        /// <summary>启动 MAX 初始化或复用已有配置.</summary>
        private void StartMax()
        {
            if (this._disposed)
                return;

            try
            {
                this._max.Start();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"MAX 初始化步骤异常. {exception}");
            }
        }

        /// <summary>Firebase 状态变化时同步公开状态, 就绪后补写归因初始用户属性.</summary>
        private void OnFirebaseChanged()
        {
            if (this._disposed)
                return;

            this.PublishState();
            if (this._disposed)
                return;

            // Firebase 可能晚于 Adjust 启动完成, 此时按当前归因补写默认值或真实归因字段.
            if (this._firebase.IsReady)
            {
                try
                {
                    this._attribution.ApplyFirebaseUserProperties();
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"同步归因用户属性异常, 继续初始化. {exception}");
                }
            }
        }

        /// <summary>首次归因到达时刷新状态快照.</summary>
        private void OnAttributionChanged()
        {
            if (!this._disposed)
                this.PublishState();
        }

        /// <summary>MAX 状态变化时发布状态, 首次就绪后再等待 5 帧开放预加载.</summary>
        private void OnMaxChanged()
        {
            if (this._disposed)
                return;

            this.PublishState();
            if (this._disposed || !this._max.IsReady || this._preloadScheduled)
                return;

            this._preloadScheduled = true;
            this.ScheduleFrames(5, this.StartPreloads, "全屏预加载");
        }

        /// <summary>MAX 就绪 5 帧后开放活动流程并触发已启用格式的首轮预加载.</summary>
        private void StartPreloads()
        {
            if (this._disposed || !this._max.IsReady)
                return;

            // 创建失败由 Banner 单独处理. 平台同步回调可触发退出, 此时不再发起全屏首载.
            Banner?.Start();
            if (this._disposed)
                return;
            this._activeFlow = this._flow;
            try
            {
                this._flow.PreloadOnSdkReady();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"全屏首轮预加载异常, 广告流程保持可用. {exception}");
            }
        }

        /// <summary>安排一个帧步骤并隔离调度器异常.</summary>
        /// <param name="frames">等待的非负帧数.</param>
        /// <param name="callback">到期时执行的步骤.</param>
        /// <param name="name">日志中的步骤名称.</param>
        private void ScheduleFrames(int frames, Action callback, string name)
        {
            // 调度器可能在登记成功后抛错, 原任务和异常分支必须共用本步骤的执行资格.
            var started = false;
            void RunOnce()
            {
                if (this._disposed || started)
                    return;
                started = true;
                callback();
            }

            // 正常路径严格遵循约定的帧序. 仅登记失败时在同一主线程推进当前步骤.
            try
            {
                this._frameScheduler.Schedule(frames, RunOnce);
            }
            catch (Exception exception)
            {
                if (started)
                {
                    AdsLog.Error($"{name} 步骤已执行后发生异常, 跳过重复调用. {exception}");
                    return;
                }
                AdsLog.Warn($"安排 {name} 帧步骤失败, 立即执行一次. {exception}");
                RunOnce();
            }
        }

        /// <summary>根据各平台状态构造不可变快照, 未就绪的 MAX 字段保持未知值.</summary>
        /// <returns>本次状态快照.</returns>
        private AdSdkState BuildState()
        {
            var maxReady = this._max.IsReady;
            return new AdSdkState(
                this._firebase.IsReady,
                this._firebase.RemoteConfigApplied,
                this._attribution.IsReady,
                maxReady,
                maxReady ? AdCountry.Normalize(this._max.CountryCode) : "UNKNOWN",
                maxReady ? this._max.ConsentFlowGeography : AdConsentFlowGeography.Unknown,
                maxReady ? this._max.AppTrackingStatus : AdAppTrackingStatus.Unknown,
                this._firebase.Error,
                this._firebase.RemoteConfigError,
                this._attribution.Error,
                this._max.Error);
        }

        /// <summary>状态字段发生变化时复制快照并通知宿主.</summary>
        private void PublishState()
        {
            var next = this.BuildState();
            if (StatesEqual(this._state, next))
                return;

            // 先发布就绪状态供发送入口复查, 再交付已冻结的首轮决策. 后续 Remote Config 通知不能重复投递.
            var firebaseBecameReady = next.FirebaseReady && !this._state.FirebaseReady;
            this._state = next;
            if (firebaseBecameReady)
            {
                this._firebaseEvents?.FinishStartup(true);
                if (this._disposed)
                    return;
            }

            var callback = this._onStateChanged;
            if (callback == null)
                return;

            try
            {
                callback(next);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"初始化状态回调异常, 初始化继续执行. {exception}");
            }
        }

        /// <summary>比较两个状态快照是否需要触发宿主回调.</summary>
        /// <param name="left">上一次发布的快照.</param>
        /// <param name="right">本次构造的快照.</param>
        /// <returns>全部状态和错误字段相等时为 true.</returns>
        private static bool StatesEqual(AdSdkState left, AdSdkState right)
        {
            return left.FirebaseReady == right.FirebaseReady
                && left.RemoteConfigApplied == right.RemoteConfigApplied
                && left.AttributionReady == right.AttributionReady
                && left.MaxReady == right.MaxReady
                && string.Equals(left.CountryCode, right.CountryCode, StringComparison.Ordinal)
                && left.ConsentFlowGeography == right.ConsentFlowGeography
                && left.AppTrackingStatus == right.AppTrackingStatus
                && string.Equals(left.FirebaseError, right.FirebaseError, StringComparison.Ordinal)
                && string.Equals(left.RemoteConfigError, right.RemoteConfigError, StringComparison.Ordinal)
                && string.Equals(left.AttributionError, right.AttributionError, StringComparison.Ordinal)
                && string.Equals(left.MaxError, right.MaxError, StringComparison.Ordinal);
        }

        /// <summary>停止帧步骤并释放平台适配器、流程和调度器, 允许下一轮重新初始化.</summary>
        public void Dispose()
        {
            if (this._disposed)
                return;

            // 先禁止新步骤和异步回调更新状态, 再按依赖顺序释放资源.
            this._disposed = true;
            this._firebase.Changed -= this.OnFirebaseChanged;
            this._attribution.Changed -= this.OnAttributionChanged;
            this._max.Changed -= this.OnMaxChanged;
            this._activeFlow = null;
            this._firebaseEvents?.FinishStartup(false);

            DisposeSafely(this._frameScheduler, "帧调度器");
            DisposeSafely(this._firebase, "Firebase 初始化");
            DisposeSafely(this._attribution, "归因初始化");
            DisposeSafely(Banner, "Banner 视图");
            DisposeSafely(this._max, "MAX 生命周期");
            DisposeSafely(this._flow, "广告流程");
            DisposeSafely(this._platform, "全屏平台");
        }

        /// <summary>释放单个资源并隔离异常, 保证退出时其余资源仍被释放.</summary>
        /// <param name="resource">待释放资源, 可为空.</param>
        /// <param name="name">日志中的资源名称.</param>
        private static void DisposeSafely(IDisposable resource, string name)
        {
            if (resource == null)
                return;

            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"释放 {name} 异常, 继续清理其他资源. {exception}");
            }
        }
    }
}
