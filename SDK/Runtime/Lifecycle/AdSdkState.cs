using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Lifecycle
{
    /// <summary>AdsManager 初始化与平台就绪状态的不可变快照.</summary>
    public readonly struct AdSdkState
    {
        /// <summary>记录初始化状态和失败原因, 只由运行时在状态变化时创建.</summary>
        /// <param name="firebaseReady">Firebase App 是否已可用.</param>
        /// <param name="remoteConfigApplied">Remote Config 是否已成功应用或完成默认值回退.</param>
        /// <param name="attributionReady">归因平台初始化调用是否成功.</param>
        /// <param name="maxReady">MAX 是否已返回可用配置.</param>
        /// <param name="countryCode">MAX 返回并规范化后的地区代码, 未就绪时为 UNKNOWN.</param>
        /// <param name="consentFlowGeography">MAX 返回的 Consent Flow 地理区域.</param>
        /// <param name="appTrackingStatus">MAX 返回的 iOS ATT 状态.</param>
        /// <param name="firebaseError">Firebase 初始化失败原因, 成功时为空.</param>
        /// <param name="remoteConfigError">Remote Config 降级原因, 成功时为空.</param>
        /// <param name="attributionError">归因初始化失败原因, 成功时为空.</param>
        /// <param name="maxError">MAX 初始化失败或超时原因, 成功时为空.</param>
        internal AdSdkState(
            bool firebaseReady,
            bool remoteConfigApplied,
            bool attributionReady,
            bool maxReady,
            string countryCode,
            AdConsentFlowGeography consentFlowGeography,
            AdAppTrackingStatus appTrackingStatus,
            string firebaseError,
            string remoteConfigError,
            string attributionError,
            string maxError)
        {
            this.FirebaseReady = firebaseReady;
            this.RemoteConfigApplied = remoteConfigApplied;
            this.AttributionReady = attributionReady;
            this.MaxReady = maxReady;
            this.CountryCode = countryCode ?? "UNKNOWN";
            this.ConsentFlowGeography = consentFlowGeography;
            this.AppTrackingStatus = appTrackingStatus;
            this.FirebaseError = firebaseError;
            this.RemoteConfigError = remoteConfigError;
            this.AttributionError = attributionError;
            this.MaxError = maxError;
        }

        /// <summary>尚未初始化或已经释放时的空状态.</summary>
        public static AdSdkState Empty { get; } = new AdSdkState(
            false,
            false,
            false,
            false,
            "UNKNOWN",
            AdConsentFlowGeography.Unknown,
            AdAppTrackingStatus.Unknown,
            null,
            null,
            null,
            null);

        /// <summary>Firebase App 依赖检查成功并完成基础配置后为 true.</summary>
        public bool FirebaseReady { get; }

        /// <summary>Remote Config 已应用远程值或回退默认值后为 true.</summary>
        public bool RemoteConfigApplied { get; }

        /// <summary>归因平台初始化调用成功并可接收归因事件时为 true.</summary>
        public bool AttributionReady { get; }

        /// <summary>MAX 返回有效初始化配置后为 true.</summary>
        public bool MaxReady { get; }

        /// <summary>MAX 提供并规范化后的地区代码, 未就绪时为 UNKNOWN.</summary>
        public string CountryCode { get; }

        /// <summary>MAX 返回的 Consent Flow 用户地理区域.</summary>
        public AdConsentFlowGeography ConsentFlowGeography { get; }

        /// <summary>MAX 返回的 iOS ATT 状态, 其他平台为 Unknown.</summary>
        public AdAppTrackingStatus AppTrackingStatus { get; }

        /// <summary>Firebase 初始化失败原因, 成功时为空.</summary>
        public string FirebaseError { get; }

        /// <summary>Remote Config 拉取失败或超时后的降级原因, 成功时为空.</summary>
        public string RemoteConfigError { get; }

        /// <summary>归因平台初始化失败原因, 成功时为空.</summary>
        public string AttributionError { get; }

        /// <summary>MAX 初始化失败或超时原因, 成功时为空.</summary>
        public string MaxError { get; }
    }
}
