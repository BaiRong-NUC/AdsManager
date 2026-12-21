using System;
using System.Collections.Generic;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Lifecycle
{
    /// <summary>按旧 SDK 帧顺序编排 Firebase、Adjust、MAX 与全屏预加载, 并维护统一状态快照.</summary>
    public sealed class AdSdkRuntime : IDisposable
    {
        private readonly AdFlow _flow; // 本次运行创建的广告流程, 在 MAX 就绪前仅用于记录启动中的拒绝.
        private readonly IDisposable _platform; // 可选的全屏平台资源, 退出时随运行时一起释放.
        private readonly FirebaseBootstrap _firebase; // Firebase 依赖检查、基础配置与 Remote Config.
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

        /// <summary>Firebase App 是否已就绪, 供默认广告出口动态判断是否允许发送.</summary>
        internal bool IsFirebaseReady => this._firebase.IsReady;

        /// <summary>MAX 是否实际返回过非空地区, 决定是否覆盖宿主模型输入中的地区.</summary>
        internal bool HasMaxCountryCode => this._max.HasCountryCode;

        /// <summary>MAX 规范化后的地区代码, 仅在 HasMaxCountryCode 为真时作为模型输入.</summary>
        internal string MaxCountryCode => this._max.CountryCode;

        /// <summary>初始化受理后立即存在的流程, 仅用于记录 MAX 就绪前的展示机会.</summary>
        internal AdFlow PendingFlow => this._flow;

        /// <summary>MAX 就绪并到达预加载帧后开放给游戏入口的流程.</summary>
        internal AdFlow ActiveFlow => this._activeFlow;

        /// <summary>绑定冻结配置、广告流程与各平台适配器, 不在此阶段调用任何第三方初始化.</summary>
        /// <param name="config">宿主启动配置, 运行时复制其中平台配置后冻结使用.</param>
        /// <param name="flow">本次运行的广告流程, 在 MAX 就绪前不开放展示.</param>
        /// <param name="platform">可选的全屏平台资源, 由运行时统一释放.</param>
        /// <param name="firebasePlatform">Firebase 平台适配器.</param>
        /// <param name="attributionPlatform">归因平台适配器.</param>
        /// <param name="frameScheduler">按帧推进初始化步骤的调度器.</param>
        /// <param name="timeoutScheduler">可选的超时调度器, 用于依赖检查、Remote Config 和 MAX 超时.</param>
        /// <param name="keyValueStore">首次版本等本地键值的存储.</param>
        /// <param name="attributionEventLogger">可选的 Firebase 事件写入方法, 用于 ls_adjust_callback.</param>
        internal AdSdkRuntime(
            AdsConfig config,
            AdFlow flow,
            IDisposable platform,
            IFirebasePlatform firebasePlatform,
            IAttributionPlatform attributionPlatform,
            IFrameScheduler frameScheduler,
            IScheduler timeoutScheduler,
            IAdKeyValueStore keyValueStore,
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
                logAttributionEvent);
            this._max = new MaxSdkLifecycle(config.MaxInitializationTimeout, timeoutScheduler);

            this._firebase.Changed += this.OnFirebaseChanged;
            this._attribution.Changed += this.OnAttributionChanged;
            this._max.Changed += this.OnMaxChanged;
            this._state = this.BuildState();
        }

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
            try
            {
                this._frameScheduler.Schedule(frames, callback);
            }
            catch (Exception exception)
            {
                AdsLog.Error($"安排 {name} 帧步骤失败. {exception}");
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
                maxReady ? this._max.CountryCode : "UNKNOWN",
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

            this._state = next;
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
        /// <returns>任一字段变化时为 true.</returns>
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

        /// <summary>停止帧步骤如下并释放平台适配器、流程和调度器, 允许下一轮重新初始化.</summary>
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

            DisposeSafely(this._frameScheduler, "帧调度器");
            DisposeSafely(this._firebase, "Firebase 初始化");
            DisposeSafely(this._attribution, "归因初始化");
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
