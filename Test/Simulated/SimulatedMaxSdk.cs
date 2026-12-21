using System;
using System.Collections.Generic;

// 只编入 .NET 离线工程. 平台适配器直接使用发布源码, 所有 MAX 调用均在内存中完成.
namespace LSFramework.Ads.Test.Simulated
{
    /// <summary>模拟游戏已经初始化的 MAX. 库存和展示由测试按实际通知顺序推进.</summary>
    internal static class MaxSdk
    {
        internal static bool Initialized { get; set; } = true; // 模拟 MAX 当前是否已经初始化.
        internal static bool AutoCompleteInitialization { get; set; } = true; // 调用初始化后是否立即回调成功.
        internal static bool ThrowOnInitialize { get; set; } // 模拟初始化调用同步抛错.
        internal static bool ThrowOnGetConfiguration { get; set; } // 模拟读取已有配置同步抛错.
        internal static int InitializeCalls { get; private set; } // 累计 InitializeSdk 调用次数.
        internal static int GetConfigurationCalls { get; private set; } // 累计 GetSdkConfiguration 调用次数.
        internal static bool InitializationSucceeded { get; set; } = true; // 回调配置中的初始化成功标记.
        internal static string CountryCode { get; set; } = "US"; // 回调配置中的国家代码.
        internal static MaxSdkBase.ConsentFlowUserGeography ConsentFlowGeography { get; set; } =
            MaxSdkBase.ConsentFlowUserGeography.Other; // 回调配置中的 Consent Flow 地理区域.
        internal static MaxSdkBase.AppTrackingStatus TrackingStatus { get; set; } =
            MaxSdkBase.AppTrackingStatus.Authorized; // 回调配置中的 iOS ATT 状态.
        internal static bool HasTrackingStatus { get; set; } = true; // 模拟平台是否提供 ATT 字段.
        internal static string LoadedUnit { get; private set; } // 最近一次平台请求的单元.
        internal static string ShownUnit { get; private set; } // 最近一次平台收到的展示单元.

        /// <summary>重置模拟 MAX 到现有用例默认的已初始化且未出错状态.</summary>
        internal static void Reset()
        {
            // 恢复默认状态, 防止前一个生命周期用例的失败注入或待回调状态影响后续用例.
            Initialized = true;
            AutoCompleteInitialization = true;
            ThrowOnInitialize = false;
            ThrowOnGetConfiguration = false;
            InitializeCalls = 0;
            GetConfigurationCalls = 0;
            InitializationSucceeded = true;
            CountryCode = "US";
            ConsentFlowGeography = MaxSdkBase.ConsentFlowUserGeography.Other;
            TrackingStatus = MaxSdkBase.AppTrackingStatus.Authorized;
            HasTrackingStatus = true;
            LoadedUnit = null;
            ShownUnit = null;
            MaxSdkCallbacks.Reset();
        }

        /// <summary>查询模拟 MAX 是否已初始化.</summary>
        /// <returns>当前模拟状态.</returns>
        internal static bool IsInitialized() => Initialized;

        /// <summary>返回当前模拟配置, 供生命周期复用或测试检查其读取次数.</summary>
        /// <returns>包含当前模拟字段的 MAX 配置.</returns>
        internal static MaxSdkBase.SdkConfiguration GetSdkConfiguration()
        {
            GetConfigurationCalls++;
            if (ThrowOnGetConfiguration)
                throw new InvalidOperationException("模拟读取 MAX 配置失败.");
            return CreateConfiguration();
        }

        /// <summary>模拟一次 MAX 初始化调用, 并按测试开关同步回调.</summary>
        internal static void InitializeSdk()
        {
            InitializeCalls++;
            if (ThrowOnInitialize)
                throw new InvalidOperationException("模拟 MAX 初始化失败.");
            if (Initialized)
                throw new InvalidOperationException("重复初始化游戏已启动的 MAX.");

            // 旧的生命周期入口仍要求同步就绪, 需要延迟回调的用例显式关闭自动完成.
            if (AutoCompleteInitialization)
                CompleteInitialization();
        }

        /// <summary>模拟平台完成初始化并投递成功回调, 供用例控制 +10 帧之后的异步时序.</summary>
        internal static void CompleteInitialization()
        {
            Initialized = true;
            MaxSdkCallbacks.OnSdkInitializedEvent?.Invoke(CreateConfiguration());
        }

        /// <summary>按当前注入字段构造一份新的模拟配置.</summary>
        /// <returns>与平台回调签名一致的配置对象.</returns>
        private static MaxSdkBase.SdkConfiguration CreateConfiguration()
        {
            return new MaxSdkBase.SdkConfiguration
            {
                IsSuccessfullyInitialized = InitializationSucceeded,
                CountryCode = CountryCode,
                ConsentFlowUserGeography = ConsentFlowGeography,
                AppTrackingStatus = TrackingStatus,
                HasAppTrackingStatus = HasTrackingStatus
            };
        }

        /// <summary>记录插屏请求, 测试稍后发送加载终态.</summary>
        /// <param name="unit">被请求的插屏广告单元.</param>
        internal static void LoadInterstitial(string unit) => LoadedUnit = unit;

        /// <summary>记录激励请求, 测试稍后发送加载终态.</summary>
        /// <param name="unit">被请求的激励广告单元.</param>
        internal static void LoadRewardedAd(string unit) => LoadedUnit = unit;

        /// <summary>仅为测试最近加载的单元确认平台库存.</summary>
        /// <param name="unit">需复核的插屏广告单元.</param>
        /// <returns>匹配当前请求时为真.</returns>
        internal static bool IsInterstitialReady(string unit) => unit == LoadedUnit;

        /// <summary>复核测试激励广告库存.</summary>
        /// <param name="unit">需复核的激励广告单元.</param>
        /// <returns>匹配当前请求时为真.</returns>
        internal static bool IsRewardedAdReady(string unit) => unit == LoadedUnit;

        /// <summary>记录一次插屏提交, 不主动模拟成功.</summary>
        /// <param name="unit">展示单元.</param>
        /// <param name="placement">游戏提供的版位.</param>
        internal static void ShowInterstitial(string unit, string placement) => ShownUnit = unit + "/" + placement;

        /// <summary>记录一次激励提交, 发奖由测试控制.</summary>
        /// <param name="unit">展示单元.</param>
        /// <param name="placement">游戏提供的版位.</param>
        internal static void ShowRewardedAd(string unit, string placement) => ShownUnit = unit + "/" + placement;
    }

    /// <summary>提供可检查订阅和退订结果的进程级回调, 测试直接模拟平台发出事件.</summary>
    internal static class MaxSdkCallbacks
    {
        internal static Action<MaxSdkBase.SdkConfiguration> OnSdkInitializedEvent { get; set; } // 平台就绪通知.
        internal static Callbacks Interstitial { get; } = new Callbacks(); // 插屏独立的回调入口.
        internal static Callbacks Rewarded { get; } = new Callbacks(); // 激励独立的回调入口.

        /// <summary>清空所有模拟回调订阅, 防止跨用例残留事件处理者.</summary>
        internal static void Reset()
        {
            OnSdkInitializedEvent = null;
            Interstitial.Clear();
            Rewarded.Clear();
        }

        /// <summary>用与 MAX 相同的参数传入可控的平台信息, 支持对比停用格式的全部订阅.</summary>
        internal sealed class Callbacks
        {
            internal Action<string, MaxSdkBase.AdInfo> OnAdLoadedEvent { get; set; } // 加载成功.
            internal Action<string, MaxSdkBase.ErrorInfo> OnAdLoadFailedEvent { get; set; } // 加载失败.
            internal Action<string, MaxSdkBase.AdInfo> OnAdDisplayedEvent { get; set; } // 确认展示.
            internal Action<string, MaxSdkBase.AdInfo> OnAdClickedEvent { get; set; } // 点击素材.
            internal Action<string, MaxSdkBase.AdInfo> OnAdHiddenEvent { get; set; } // 平台关闭.
            internal Action<string, MaxSdkBase.AdInfo> OnAdRevenuePaidEvent { get; set; } // 收益到账.
            internal Action<string, MaxSdkBase.Reward, MaxSdkBase.AdInfo> OnAdReceivedRewardEvent { get; set; } // 交付奖励.
            internal Action<string, MaxSdkBase.ErrorInfo, MaxSdkBase.AdInfo> OnAdDisplayFailedEvent { get; set; } // 展示失败.

            internal bool IsEmpty => OnAdLoadedEvent == null && OnAdLoadFailedEvent == null && OnAdDisplayedEvent == null &&
                OnAdClickedEvent == null && OnAdHiddenEvent == null && OnAdRevenuePaidEvent == null &&
                OnAdReceivedRewardEvent == null && OnAdDisplayFailedEvent == null; // 任一订阅泄漏都能被检测.

            /// <summary>清空当前格式的全部模拟回调.</summary>
            internal void Clear()
            {
                OnAdLoadedEvent = null;
                OnAdLoadFailedEvent = null;
                OnAdDisplayedEvent = null;
                OnAdClickedEvent = null;
                OnAdHiddenEvent = null;
                OnAdRevenuePaidEvent = null;
                OnAdReceivedRewardEvent = null;
                OnAdDisplayFailedEvent = null;
            }
        }
    }

    /// <summary>只模拟适配器消费的公开 MAX 字段. 实际插件签名由 Unity 分平台编译校验.</summary>
    internal static class MaxSdkBase
    {
        internal enum ConsentFlowUserGeography
        {
            Unknown,
            Gdpr,
            Other
        }

        internal enum AppTrackingStatus
        {
            Unavailable,
            NotDetermined,
            Restricted,
            Denied,
            Authorized
        }

        internal sealed class SdkConfiguration
        {
            internal bool IsSuccessfullyInitialized { get; set; } // 平台是否已成功初始化.
            internal string CountryCode { get; set; } // 平台返回的设备国家代码.
            internal ConsentFlowUserGeography ConsentFlowUserGeography { get; set; } // Consent Flow 地理区域.
            internal AppTrackingStatus AppTrackingStatus { get; set; } // iOS ATT 状态.
            internal bool HasAppTrackingStatus { get; set; } // 离线模拟是否提供 ATT 字段.
        }

        internal readonly struct Reward { }
        internal enum ErrorCode { InvalidAdUnitId = -5603 }
        internal enum MaxAdLoadState { AdLoadNotAttempted, AdLoaded, FailedToLoad }

        internal sealed class AdInfo
        {
            internal string AdUnitIdentifier { get; set; } // 广告信息携带的单元 ID.
            internal string Placement { get; set; } // 平台回传的版位.
            internal string NetworkName { get; set; } // 胜出渠道.
            internal string CreativeIdentifier { get; set; } // 素材标识.
            internal string RevenuePrecision { get; set; } // 收益精度.
            internal double Revenue { get; set; } // 估值或实收美元数.
            internal WaterfallInfo WaterfallInfo { get; set; } // 加载成功响应容器.
        }

        internal sealed class ErrorInfo
        {
            internal ErrorCode Code { get; set; } // 失败分类.
            internal string Message { get; set; } // 模拟失败原因.
            internal WaterfallInfo WaterfallInfo { get; set; } // 失败响应容器.
        }

        internal sealed class WaterfallInfo
        {
            internal List<NetworkResponse> NetworkResponses { get; } = new List<NetworkResponse>(); // 渠道响应序列.
        }

        internal sealed class MediatedNetworkInfo
        {
            internal string Name { get; set; } // 渠道名称.
        }

        internal sealed class NetworkResponse
        {
            internal MediatedNetworkInfo MediatedNetwork { get; set; } // 渠道元数据.
            internal MaxAdLoadState AdLoadState { get; set; } // 加载结果.
            internal long LatencyMillis { get; set; } // 模拟耗时.
            internal ErrorInfo Error { get; set; } // 可选错误.
        }
    }
}
