#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Storage.Statistics;
using UnityEngine;

namespace LSFramework.Ads
{
    /// <summary>仅复制到隔离工程的 SDK 程序集. 五个厂商接口都在本地处理, 保留真实的库存和展示流程.</summary>
    public sealed class PlaybackPlatform : IAdLoader, IAdPresenter, IMaxSdkPlatform,
        IFirebasePlatform, IAttributionPlatform, IBannerPlatform
    {
        private readonly HashSet<string> _ready = new HashSet<string>(); // 仅模拟已加载且未被取走的单元.
        private Action<MaxSdkConfiguration> _initialized; // SDK 实际注册的就绪回调.
        private IAdPlatformCallbacks _callbacks; // 本轮真实加载流程.
        private IReadOnlyDictionary<string, object> _defaults; // Ant 本地远程配置默认值.
        private bool _disposed; // 退出后阻断跨运行回调.

        public static readonly List<string> Loads = new List<string>(); // 实际请求顺序, 校验退档和补货.
        public static readonly List<(string Name, IReadOnlyDictionary<string, object> Fields)> Events = new(); // 本地事件出口.
        public static readonly List<double> Attributed = new List<double>(); // Adjust 本地接收的每笔美元实收.
        public static double? Price { get; set; } // 下一轮模型返回价, 初始为空时走 Base.
        public static string FailNextUnit { get; set; } // 下一次指定单元加载只失败一次.
        public static IAdPresentation Pending { get; private set; } // 当前持有真实库存的展示会话.
        public static int Shows { get; private set; } // 已经交给平台的全屏次数.
        public static int BannerCreates { get; private set; } // 原生视图创建次数.
        public static bool BannerVisible { get; private set; } // 模拟平台收到的最终显隐意图.
        public bool IsInitialized { get; private set; }
        public bool ReturnsLoadId => true;
        public string ApplicationVersion => Application.version;
        public event Action Loaded;
        public event Action LoadFailed;
        public event Action<double, string> RevenuePaid;

        /// <summary>两个构建目标使用同样的假单元. 真实配置在原始隔离导入阶段独立核对.</summary>
        /// <param name="config">交给实际 SDK 入口的 Ant 配置, 仅在回放副本替换平台数据.</param>
        internal static void Configure(AdsConfig config)
        {
            if (Application.companyName != "AntOffline" || !Application.productName.StartsWith("AntPlacementQA", StringComparison.Ordinal))
                throw new InvalidOperationException("拒绝在游戏原工程注入模拟平台.");

            // 初次没有历史时仅备 Base, 后续可精确测试等于分界、退档和已准备库存的选择.
            config.RewardedIds = new[] { "rv-base", "rv-low", "rv-high" };
            config.InterstitialIds = new[] { "in-base", "in-low", "in-high" };
            config.RewardedBoundaries = new[] { 10d };
            config.InterstitialBoundaries = new[] { 10d };
            config.InterstitialProbe.Enabled = false;
            config.Model = _ => Task.FromResult(Price);
            config.Tracking.ModelVersion = "ant-playback";
            config.Tracking.LocalFiles = true;
            config.Tracking.IsTest = true;
            // 每轮独立恢复空广告历史, 避免前一次回放的实收价改变下一次冷启动的备货顺序.
            var history = Path.Combine(Application.temporaryCachePath, "AntPlayback", Guid.NewGuid().ToString("N"));
            config.Tracking.StatisticsStore = new AdStatisticsFileStore(history);
            config.Banner.AdUnitId = "qa-banner";
        }

        /// <summary>绑定 SDK 用于核对真实发单标识的接收器.</summary>
        /// <param name="callbacks">当前运行的广告流程.</param>
        internal void Bind(IAdPlatformCallbacks callbacks) => this._callbacks = callbacks;

        /// <inheritdoc />
        public void Subscribe(Action<MaxSdkConfiguration> initialized) => this._initialized = initialized;

        /// <inheritdoc />
        public MaxSdkConfiguration GetConfiguration() =>
            new MaxSdkConfiguration(true, "US", AdConsentFlowGeography.Other, AdAppTrackingStatus.Unknown);

        /// <inheritdoc />
        public void Initialize()
        {
            IsInitialized = true;
            this._initialized?.Invoke(GetConfiguration());
        }

        /// <inheritdoc />
        public async void Load(AdFormat format, string adUnitId, string loadId)
        {
            // 留一帧在途状态, 让测试可以在关闭与补货之间复核互斥和无库存请求.
            Loads.Add(adUnitId);
            await Awaitable.NextFrameAsync();
            if (this._disposed)
                return;
            if (adUnitId == FailNextUnit)
            {
                FailNextUnit = null;
                this._callbacks.OnAdLoadFailed(format, adUnitId, "本地模拟无填充", errorCode: 204, loadId: loadId);
                return;
            }

            // 实际单元价值由已成功的加载提供, 避免 Base 估值较高时盖过梯度档.
            this._ready.Add(adUnitId);
            var usd = adUnitId.EndsWith("-base", StringComparison.Ordinal) ? 0.001 : 0.012;
            var info = new AdPlatformInfo { Network = "Local", ValueUsd = usd, Precision = "exact" };
            this._callbacks.OnAdLoaded(format, adUnitId, loadId, info);
        }

        /// <summary>查询当前假单元是否仍有一条可用库存.</summary>
        /// <param name="format">业务请求的格式, 两种格式使用独立标识.</param>
        /// <param name="id">本次复核的单元标识.</param>
        /// <returns>加载成功且尚未被占用时为真.</returns>
        public bool IsReady(AdFormat format, string id) => this._ready.Contains(id);

        /// <inheritdoc />
        public void Show(IAdPresentation session)
        {
            if (Pending != null || !this._ready.Remove(session.AdUnitId))
                throw new InvalidOperationException("重复占用全屏或消耗未加载的库存.");
            Pending = session;
            Shows++;
        }

        /// <summary>取出当前会话, 允许关闭回调中立即再次提交, 原会话由用例投递指定顺序的回调.</summary>
        /// <returns>本轮已经实际提交到模拟平台的会话.</returns>
        public static IAdPresentation Take()
        {
            var session = Pending ?? throw new InvalidOperationException("当前没有待结算的回放广告.");
            Pending = null;
            return session;
        }

        /// <inheritdoc />
        public void Create(BannerConfig config)
        {
            BannerCreates++;
            if (config.AdUnitId == "qa-banner")
                Load();
            else
                this.LoadFailed?.Invoke();
        }

        /// <inheritdoc />
        public void Load() => this.Loaded?.Invoke();

        /// <inheritdoc />
        public void Show()
        {
            BannerVisible = true;
            this.RevenuePaid?.Invoke(0.0001, "Local");
        }

        /// <inheritdoc />
        public void Hide() => BannerVisible = false;

        /// <inheritdoc />
        public Task<FirebaseDependencyStatus> CheckAndFixDependenciesAsync() =>
            Task.FromResult(FirebaseDependencyStatus.Available);

        /// <inheritdoc />
        public Task SetRemoteConfigDefaultsAsync(IReadOnlyDictionary<string, object> defaults)
        {
            this._defaults = defaults;
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task FetchRemoteConfigAsync(TimeSpan cacheExpiration) => Task.CompletedTask;

        /// <inheritdoc />
        public Task ActivateRemoteConfigAsync() => Task.CompletedTask;

        /// <inheritdoc />
        public RemoteConfigValue GetRemoteConfigValue(string key) =>
            this._defaults.TryGetValue(key, out var value) ? RemoteConfigValue.FromDefault(value) : default;

        /// <inheritdoc />
        public void LogEvent(string name, IReadOnlyDictionary<string, object> parameters) => Events.Add((name, parameters));

        // 回放只核对本地事件, 其余厂商出口为空实现, 不创建平台对象.
        /// <inheritdoc />
        public void SetCrashlyticsUncaughtExceptionsAsFatal(bool enabled) { }

        /// <inheritdoc />
        public void SetUserProperty(string name, string value) { }

        /// <inheritdoc />
        public void Initialize(AttributionConfig config, Action<AttributionInfo> attributionChanged) { }

        /// <inheritdoc />
        public void TrackRevenue(string adUnitId, string network, string placement, double usd) => Attributed.Add(usd);

        /// <inheritdoc />
        public void TrackEvent(string token) { }

        /// <inheritdoc />
        public void Dispose()
        {
            this._disposed = true;
            this._ready.Clear();
        }
    }
}
#endif
