using System;
using System.Collections.Generic;

// 只编入 .NET 离线工程. 平台适配器直接使用发布源码, 所有 MAX 调用均在内存中完成.
namespace LSFramework.Ads.Test.Simulated
{
    /// <summary>模拟游戏已经初始化的 MAX. 库存和展示由测试按实际通知顺序推进.</summary>
    internal static class MaxSdk
    {
        internal static string LoadedUnit { get; private set; } // 最近一次平台请求的单元.
        internal static string ShownUnit { get; private set; } // 最近一次平台收到的展示单元.

        /// <summary>模拟游戏已经完成平台初始化.</summary>
        /// <returns>始终为真, 适配器应当直接开放首轮加载.</returns>
        internal static bool IsInitialized() => true;

        /// <summary>宿主已初始化, 再次启动平台应当立即使测试失败.</summary>
        internal static void InitializeSdk() => throw new InvalidOperationException("重复初始化游戏已启动的 MAX.");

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
        }
    }

    /// <summary>只模拟适配器消费的公开 MAX 字段. 实际插件签名由 Unity 分平台编译校验.</summary>
    internal static class MaxSdkBase
    {
        internal sealed class SdkConfiguration { }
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
