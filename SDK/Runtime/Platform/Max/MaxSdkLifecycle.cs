using System;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>管理 MAX 初始化或复用, 并保存国家码、Consent Flow 地理区域和 iOS ATT 状态.</summary>
    public sealed class MaxSdkLifecycle : IDisposable
    {
        private readonly IMaxSdkPlatform _platform; // 只访问本次注入的查询、订阅与启动入口.
        private bool _released; // 成功和退出共享一次退订, 兼容非幂等平台.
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

        /// <summary>MAX 提供的原始地区代码, 规范化由运行时发布状态时完成.</summary>
        public string CountryCode { get; private set; }

        /// <summary>MAX 返回的 Consent Flow 用户地理区域.</summary>
        public AdConsentFlowGeography ConsentFlowGeography { get; private set; } = AdConsentFlowGeography.Unknown;

        /// <summary>MAX 返回的 iOS ATT 状态, 其他平台保持 Unknown.</summary>
        public AdAppTrackingStatus AppTrackingStatus { get; private set; } = AdAppTrackingStatus.Unknown;

        /// <summary>MAX 就绪或失败状态发生变化时触发.</summary>
        public event Action Changed;

        /// <summary>提供独立调用时沿用的默认 MAX 适配器.</summary>
        /// <param name="timeout">等待就绪的最长时间.</param>
        /// <param name="timeoutScheduler">可选的超时调度器.</param>
        public MaxSdkLifecycle(TimeSpan timeout, IScheduler timeoutScheduler = null)
            : this(new MaxSdkPlatform(), timeout, timeoutScheduler)
        {
        }

        /// <summary>接收宿主组装的平台和调度器, 无需访问任何 MAX 静态对象.</summary>
        /// <param name="platform">当前运行独享的 MAX 平台适配器.</param>
        /// <param name="timeout">等待就绪的最长时间, 小于等于零时关闭超时.</param>
        /// <param name="timeoutScheduler">可选的超时调度器.</param>
        public MaxSdkLifecycle(IMaxSdkPlatform platform, TimeSpan timeout, IScheduler timeoutScheduler = null)
        {
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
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

            try
            {
                // 先绑定再查询, 即便适配器在绑定时同步发布就绪, 也只会开放一次流程.
                this._platform.Subscribe(this.OnSdkInitialized);
                if (this._disposed || this._ready)
                    return;

                // 宿主或其他模块已经初始化时只读回配置, 不再次调用 InitializeSdk.
                if (this._platform.IsInitialized)
                {
                    var existing = this._platform.GetConfiguration();
                    this.ApplyConfiguration(existing, "Reuse");
                    // 其他模块可能仍在提交最终配置, 无效时保留订阅, 只接受一次后续成功.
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
                this._platform.Initialize();
            }
            catch (Exception exception)
            {
                this.Fail($"MAX 初始化失败. {exception}");
            }
        }

        /// <summary>处理 MAX 初始化回调, 成功时冻结环境信息并解除订阅.</summary>
        /// <param name="configuration">MAX 回传的设备配置.</param>
        private void OnSdkInitialized(MaxSdkConfiguration configuration)
        {
            if (this._disposed || this._ready)
                return;

            this.ApplyConfiguration(configuration, "Initialize");
        }

        /// <summary>保存有效配置并通知状态变化, 超时后迟到成功同样走此入口.</summary>
        /// <param name="configuration">MAX 返回的配置.</param>
        /// <param name="mode">本次配置来自复用还是新初始化, 仅用于日志.</param>
        private void ApplyConfiguration(MaxSdkConfiguration configuration, string mode)
        {
            if (this._disposed || this._ready)
                return;
            if (configuration == null)
            {
                this.Fail("MAX 初始化成功回调缺少配置.");
                return;
            }
            if (!configuration.Success)
            {
                this.Fail("MAX SDK 未成功初始化.");
                return;
            }

            // 先标记已完成再退订, 释放期间的重入通知不能覆盖本次配置.
            this._ready = true;
            this.DisposeTimeout();
            this.ReleasePlatform();
            this.Error = null;
            this.CountryCode = configuration.CountryCode;
            this.ConsentFlowGeography = configuration.Geography;
            this.AppTrackingStatus = configuration.TrackingStatus;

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

        /// <summary>成功或退出后解除本轮订阅, 单独隔离第三方释放异常.</summary>
        private void ReleasePlatform()
        {
            if (this._released)
                return;
            this._released = true;
            try
            {
                this._platform.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"MAX 初始化事件退订异常, 后续通知由当前状态拦截. {exception}");
            }
        }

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
            this.ReleasePlatform();
            this.DisposeTimeout();
        }
    }
}
