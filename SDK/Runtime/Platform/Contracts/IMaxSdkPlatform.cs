using System;

namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>屏蔽 MAX 静态 API. 一个实例仅服务一次运行时, 订阅、读取、初始化与释放均可在离线验证中替换.</summary>
    public interface IMaxSdkPlatform : IDisposable
    {
        /// <summary>在查询和启动之前订阅就绪通知, 调用 Dispose 时解除.</summary>
        /// <param name="initialized">本次就绪通知接收器, 缺少配置时收到空值.</param>
        void Subscribe(Action<MaxSdkConfiguration> initialized);

        /// <summary>读取当前平台是否已有初始化实例.</summary>
        bool IsInitialized { get; }

        /// <summary>读取已有实例的初始化结果.</summary>
        /// <returns>当前环境配置, 读取不到时为空.</returns>
        MaxSdkConfiguration GetConfiguration();

        /// <summary>发起一次 SDK 初始化. 只由生命周期判断是否需要调用.</summary>
        void Initialize();
    }

    /// <summary>MAX 初始化与已有实例共用的只读环境信息, 不持有厂商对象.</summary>
    public sealed class MaxSdkConfiguration
    {
        public bool Success { get; } // 厂商报告的初始化结果.
        public string CountryCode { get; } // 厂商提供的原始国家码.
        public AdConsentFlowGeography Geography { get; } // 同意流程的适用区域.
        public AdAppTrackingStatus TrackingStatus { get; } // 平台支持时提供的 ATT 状态.

        /// <summary>创建本次通知独享的环境快照.</summary>
        /// <param name="success">初始化是否成功.</param>
        /// <param name="countryCode">可为空的国家码.</param>
        /// <param name="geography">Consent Flow 区域.</param>
        /// <param name="trackingStatus">ATT 状态.</param>
        public MaxSdkConfiguration(bool success, string countryCode, AdConsentFlowGeography geography,
            AdAppTrackingStatus trackingStatus)
        {
            Success = success;
            CountryCode = countryCode;
            Geography = geography;
            TrackingStatus = trackingStatus;
        }
    }
}
