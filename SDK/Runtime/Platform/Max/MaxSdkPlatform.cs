using System;
using LSFramework.Ads.Platform.Contracts;
#if !UNITY_5_3_OR_NEWER
using LSFramework.Ads.Test.Simulated;
#endif

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>统一访问 MAX 的静态初始化入口, 在平台边界转换国家、地理范围和 ATT 状态.</summary>
    public sealed class MaxSdkPlatform : IMaxSdkPlatform
    {
        private Action<MaxSdkConfiguration> _initialized; // 当前运行时的唯一通知目标.

        /// <summary>读取 MAX 现有初始化状态.</summary>
        public bool IsInitialized => MaxSdk.IsInitialized();

        /// <summary>初始化前绑定唯一回调, 允许同一个接收器重入.</summary>
        /// <param name="initialized">本次运行时的初始化接收器.</param>
        public void Subscribe(Action<MaxSdkConfiguration> initialized)
        {
            if (initialized == null)
                throw new ArgumentNullException(nameof(initialized));
            if (this._initialized == initialized)
                return;
            if (this._initialized != null)
                throw new InvalidOperationException("MAX 初始化适配器已经绑定其他接收器.");

            // 先持有接收器, 保证事件在订阅期间同步到达也可以转发.
            this._initialized = initialized;
            MaxSdkCallbacks.OnSdkInitializedEvent += OnInitialized;
        }

        /// <summary>转发 MAX 的成功或失败通知.</summary>
        /// <param name="configuration">原始初始化结果.</param>
        private void OnInitialized(MaxSdkBase.SdkConfiguration configuration)
        {
            this._initialized?.Invoke(ConvertConfiguration(configuration));
        }

        /// <summary>转换已存在的 MAX 初始化结果.</summary>
        /// <returns>复用已有实例的只读状态.</returns>
        public MaxSdkConfiguration GetConfiguration() => ConvertConfiguration(MaxSdk.GetSdkConfiguration());

        /// <summary>调用厂商初始化入口, 复用场景由上层跳过.</summary>
        public void Initialize() => MaxSdk.InitializeSdk();

        /// <summary>复用和异步回调使用同一份转换逻辑.</summary>
        /// <param name="configuration">MAX 提供的环境信息.</param>
        /// <returns>不含第三方对象的快照, 无原始配置时为空.</returns>
        private static MaxSdkConfiguration ConvertConfiguration(MaxSdkBase.SdkConfiguration configuration)
        {
            if (configuration == null)
                return null;
            return new MaxSdkConfiguration(configuration.IsSuccessfullyInitialized, configuration.CountryCode,
                MapConsentFlowGeography(configuration.ConsentFlowUserGeography), ReadTrackingStatus(configuration));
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

        /// <summary>先清理目标再退订, 确保平台的旧委托副本无法复活已释放状态.</summary>
        public void Dispose()
        {
            if (this._initialized == null)
                return;
            this._initialized = null;
            MaxSdkCallbacks.OnSdkInitializedEvent -= OnInitialized;
        }
    }
}
