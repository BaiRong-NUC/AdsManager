using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;
#if !UNITY_5_3_OR_NEWER
using LSFramework.Ads.Test.Simulated;
#endif

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>管理 MAX 初始化或复用, 并保存国家码、Consent Flow 地理区域和 iOS ATT 状态.</summary>
    public sealed class MaxSdkLifecycle : IDisposable
    {
        private readonly TimeSpan _timeout; // 等待 OnSdkInitializedEvent 的最长时间, 小于等于零时关闭超时.
        private readonly IScheduler _timeoutScheduler; // 将超时回调投递回主线程的调度器, 可为空.
        private IDisposable _timeoutTask; // 当前等待 MAX 初始化回调的超时任务.
        private bool _started; // 防止重复订阅或重复初始化.
        private bool _disposed; // 释放后忽略迟到的平台回调和超时.
        private bool _ready; // 是否已取得有效 MAX 配置.

        /// <summary>MAX 已返回有效配置并完成事件绑定时为 true.</summary>
        public bool IsReady => this._ready;

        /// <summary>MAX 初始化失败或超时原因, 成功时为空.</summary>
        public string Error { get; private set; }

        /// <summary>MAX 返回并规范化后的地区代码, 未返回有效地区时为 UNKNOWN.</summary>
        public string CountryCode { get; private set; } = "UNKNOWN";

        /// <summary>MAX 是否实际返回过非空地区文本, 供模型输入区分未知与未提供.</summary>
        internal bool HasCountryCode { get; private set; }

        /// <summary>MAX 返回的 Consent Flow 用户地理区域.</summary>
        public AdConsentFlowGeography ConsentFlowGeography { get; private set; } = AdConsentFlowGeography.Unknown;

        /// <summary>MAX 返回的 iOS ATT 状态, 其他平台保持 Unknown.</summary>
        public AdAppTrackingStatus AppTrackingStatus { get; private set; } = AdAppTrackingStatus.Unknown;

        /// <summary>MAX 就绪或失败状态发生变化时触发.</summary>
        public event Action Changed;

        /// <summary>绑定等待上限和可选的超时调度器.</summary>
        /// <param name="timeout">等待 MAX 初始化回调的最长时间, 小于等于零时关闭超时.</param>
        /// <param name="timeoutScheduler">主线程超时调度器, 为空时不登记超时.</param>
        public MaxSdkLifecycle(TimeSpan timeout, IScheduler timeoutScheduler = null)
        {
            this._timeout = timeout;
            this._timeoutScheduler = timeoutScheduler;
        }

        /// <summary>先订阅就绪事件, 已初始化时复用配置, 否则调用一次 InitializeSdk.</summary>
        public void Start()
        {
            // 重复启动保持幂等, 不重复订阅静态回调或初始化 MAX.
            if (this._disposed || this._started)
                return;
            this._started = true;

            // 订阅必须早于初始化, 以便外部已初始化或同步回调时都能拿到配置.
            MaxSdkCallbacks.OnSdkInitializedEvent += this.OnSdkInitialized;
            try
            {
                // 宿主或其他模块已经初始化时只读回配置, 不再次调用 InitializeSdk.
                if (MaxSdk.IsInitialized())
                {
                    var existing = MaxSdk.GetSdkConfiguration();
                    this.ApplyConfiguration(existing, "Reuse");
                    // 已初始化路径不会再有平台回调, 配置无效时解除订阅避免残留静态引用.
                    if (!this._ready)
                        MaxSdkCallbacks.OnSdkInitializedEvent -= this.OnSdkInitialized;
                    return;
                }

                // 尚未初始化时登记超时并只调用一次正式初始化入口.
                if (this._timeoutScheduler != null && this._timeout > TimeSpan.Zero)
                {
                    try
                    {
                        this._timeoutTask = this._timeoutScheduler.Schedule(this._timeout, this.OnTimeout);
                    }
                    catch (Exception exception)
                    {
                        AdsLog.Warn($"MAX 初始化超时登记失败, 继续等待平台回调. {exception}");
                    }
                }

                AdsLog.Info("发起 MAX SDK 初始化.");
                MaxSdk.InitializeSdk();
            }
            catch (Exception exception)
            {
                this.Fail($"MAX 初始化失败. {exception}");
            }
        }

        /// <summary>处理 MAX 初始化回调, 成功时冻结环境信息并解除订阅.</summary>
        /// <param name="configuration">MAX 回传的设备配置.</param>
        private void OnSdkInitialized(MaxSdkBase.SdkConfiguration configuration)
        {
            if (this._disposed || this._ready)
                return;

            this.ApplyConfiguration(configuration, "Initialize");
        }

        /// <summary>保存有效配置并通知状态变化, 超时后迟到成功同样走此入口.</summary>
        /// <param name="configuration">MAX 返回的配置.</param>
        /// <param name="mode">本次配置来自复用还是新初始化, 仅用于日志.</param>
        private void ApplyConfiguration(MaxSdkBase.SdkConfiguration configuration, string mode)
        {
            if (this._disposed)
                return;
            if (configuration == null)
            {
                this.Fail("MAX 初始化成功回调缺少配置.");
                return;
            }
            if (!configuration.IsSuccessfullyInitialized)
            {
                this.Fail("MAX SDK 未成功初始化.");
                return;
            }

            // 成功配置落地后停止超时并解除静态订阅, 重复回调不再改变环境快照.
            this.DisposeTimeout();
            MaxSdkCallbacks.OnSdkInitializedEvent -= this.OnSdkInitialized;
            this._ready = true;
            this.Error = null;

            var rawCountry = configuration.CountryCode;
            this.HasCountryCode = !string.IsNullOrWhiteSpace(rawCountry);
            this.CountryCode = AdCountry.Normalize(rawCountry);
            this.ConsentFlowGeography = MapConsentFlowGeography(configuration.ConsentFlowUserGeography);
            this.AppTrackingStatus = ReadTrackingStatus(configuration);

            AdsLog.Info($"MAX SDK 已就绪, mode={mode}, country={this.CountryCode}, " +
                $"geography={this.ConsentFlowGeography}, att={this.AppTrackingStatus}.");
            this.NotifyChanged();
        }

        /// <summary>等待超时后记录错误, 保留订阅以接收可能迟到的成功回调.</summary>
        private void OnTimeout()
        {
            if (this._disposed || this._ready || this.Error != null)
                return;

            var message = $"MAX 初始化超时, timeout={this._timeout}.";
            AdsLog.Warn(message);
            this.Error = message;
            this.NotifyChanged();
        }

        /// <summary>把 MAX 地理区域枚举转换为 SDK 的厂商无关枚举.</summary>
        /// <param name="geography">MAX 配置中的地理区域.</param>
        /// <returns>SDK 状态使用的 Consent Flow 地理区域.</returns>
        private static AdConsentFlowGeography MapConsentFlowGeography(MaxSdkBase.ConsentFlowUserGeography geography)
        {
            return geography switch
            {
                MaxSdkBase.ConsentFlowUserGeography.Gdpr => AdConsentFlowGeography.Gdpr,
                MaxSdkBase.ConsentFlowUserGeography.Other => AdConsentFlowGeography.Other,
                _ => AdConsentFlowGeography.Unknown
            };
        }

        /// <summary>读取当前平台可用的 ATT 状态, Android 构建不访问 MAX 的 iOS 专属属性.</summary>
        /// <param name="configuration">MAX 返回的配置.</param>
        /// <returns>SDK 状态使用的 ATT 状态.</returns>
        private static AdAppTrackingStatus ReadTrackingStatus(MaxSdkBase.SdkConfiguration configuration)
        {
#if UNITY_5_3_OR_NEWER
#if UNITY_EDITOR || UNITY_IPHONE || UNITY_IOS
            return MapTrackingStatus(configuration.AppTrackingStatus);
#else
            return AdAppTrackingStatus.Unknown;
#endif
#else
            return configuration.HasAppTrackingStatus
                ? MapTrackingStatus(configuration.AppTrackingStatus)
                : AdAppTrackingStatus.Unknown;
#endif
        }

#if !UNITY_5_3_OR_NEWER || UNITY_EDITOR || UNITY_IPHONE || UNITY_IOS
        /// <summary>把 MAX ATT 枚举转换为 SDK 状态枚举.</summary>
        /// <param name="status">MAX 返回的 ATT 状态.</param>
        /// <returns>SDK 状态使用的 ATT 状态.</returns>
        private static AdAppTrackingStatus MapTrackingStatus(MaxSdkBase.AppTrackingStatus status)
        {
            return status switch
            {
                MaxSdkBase.AppTrackingStatus.Unavailable => AdAppTrackingStatus.Unavailable,
                MaxSdkBase.AppTrackingStatus.NotDetermined => AdAppTrackingStatus.NotDetermined,
                MaxSdkBase.AppTrackingStatus.Restricted => AdAppTrackingStatus.Restricted,
                MaxSdkBase.AppTrackingStatus.Denied => AdAppTrackingStatus.Denied,
                MaxSdkBase.AppTrackingStatus.Authorized => AdAppTrackingStatus.Authorized,
                _ => AdAppTrackingStatus.Unknown
            };
        }
#endif

        /// <summary>记录 MAX 初始化失败原因并通知状态变化.</summary>
        /// <param name="message">对外公开的失败原因.</param>
        private void Fail(string message)
        {
            if (this._disposed || this._ready)
                return;

            // 已确定失败时不再需要等待超时, 保留事件订阅给可能迟到的成功回调.
            this.DisposeTimeout();
            AdsLog.Error(message);
            this.Error = message;
            this.NotifyChanged();
        }

        /// <summary>创建 MAX 状态变化通知, 订阅方异常不打断初始化流程.</summary>
        private void NotifyChanged()
        {
            try
            {
                this.Changed?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"MAX 状态通知异常, 继续初始化. {exception}");
            }
        }

        /// <summary>释放 MAX 初始化超时任务句柄.</summary>
        private void DisposeTimeout()
        {
            var timeout = this._timeoutTask;
            this._timeoutTask = null;
            if (timeout == null)
                return;

            try
            {
                timeout.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"释放 MAX 初始化超时任务异常. {exception}");
            }
        }

        /// <summary>解除 MAX 静态事件订阅并释放超时任务.</summary>
        public void Dispose()
        {
            if (this._disposed)
                return;

            this._disposed = true;
            MaxSdkCallbacks.OnSdkInitializedEvent -= this.OnSdkInitialized;
            this.DisposeTimeout();
        }
    }
}
