using System;
using System.Threading;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Adapters.Runtime.Tracking.Local;
using LSFramework.Ads.Host.Unity.Tracking;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Adapters.Ads.Unity.Max;
using LSFramework.Ads.Utils.Scheduling;
#else
using LSFramework.Ads.Adapters.Ads.Simulated;
#endif
using LSFramework.Ads.Flow;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Host.Unity
{
    /// <summary>游戏在启动时提供的分格式广告配置.</summary>
    public sealed class AdsConfig
    {
        public AdTierModel Model { get; set; } // 启动前注入的价格预测函数, 缺省时只用基准.
        public bool LowerOnLoadFailure // 是否替代目标档原有的同档重试.
        {
            get => FlowConfig.LowerOnLoadFailure;
            set => FlowConfig.LowerOnLoadFailure = value;
        }
        internal AdFlowConfig FlowConfig { get; } // 传给核心的分格式广告单元配置.
        public AdTrackingOptions Tracking { get; } = new AdTrackingOptions(); // 在 Init 前设置本地开关、样本和接收器.

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元数组, 下标 0 为基准.</param>
        /// <param name="interstitialIds">插屏单元数组, 下标 0 为基准.</param>
        /// <param name="rewardedBoundaries">激励梯度间的美元 eCPM 分界.</param>
        /// <param name="interstitialBoundaries">插屏梯度间的美元 eCPM 分界.</param>
        public AdsConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null)
        {
            // 启用条件和各档 ID 的校验统一由核心配置处理.
            FlowConfig = new AdFlowConfig(rewardedIds, interstitialIds, rewardedBoundaries, interstitialBoundaries);
        }
    }

    /// <summary>Unity 游戏在主线程调用的激励和插屏入口.</summary>
    public static class UnityAdsManager
    {
        private static AdsConfig _config; // 游戏初始化前提供的广告配置.
        private static AdFlow _flow; // 已开放给游戏调用的广告流程.
        private static AdJsonLinesSink _local; // 宿主退出时排空的本地队列.
        private static AdStatisticsSink _statistics; // 由宿主创建和释放的统计接收器.
        public static IAdStatisticsReader Statistics => _statistics; // 未启用本地统计时为空.
#if UNITY_5_3_OR_NEWER
        private static MaxFullScreenPlatform _platform; // 本次运行订阅 MAX 事件的适配器.
        private static Scheduler _scheduler; // 绑定 Unity 主线程的共享调度器.
        private static AdFlow _pendingFlow; // 从初始化开始持有的流程, 供启动失败或退出时清理.
#endif

        /// <summary>在 Init 前保存游戏配置, 初始化后继续使用该次运行绑定的备货流程.</summary>
        /// <param name="config">游戏提供的广告单元配置.</param>
        public static void Configure(AdsConfig config)
        {
            // 已开始运行时保留原会话和库存, 防止场景切换意外替换单元.
            if (HasStarted)
            {
                AdsLog.Warn("已初始化, 忽略重复的广告配置.");
                return;
            }

            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        /// <summary>组装平台和核心, 等待 SDK 就绪后预加载已配置的格式.</summary>
        /// <returns>已受理初始化或已启动时为 true, 缺少配置、主线程上下文或启动失败时为 false.</returns>
        public static bool Init()
        {
            // 重复进入启动场景时继续使用同一份库存. 配置缺失时允许游戏配置后再试.
            if (HasStarted)
            {
                return true;
            }

            var context = SynchronizationContext.Current;
            if (_config == null || context == null)
            {
                AdsLog.Error("初始化失败, 请先 Configure 并在 Unity 主线程调用 Init.");
                return false;
            }

            // 先接入采集, 保留首轮决策和 SDK 首次就绪时的加载.
            _config.FlowConfig.Samples = _config.Tracking.BindSamples();
            var tracker = _config.Tracking.Create(out _local, out _statistics);
            _config.FlowConfig.Statistics = _statistics;
            // 详细文件和远程采集分别受宿主控制, 未配置时不能把决策快照当作训练历史.
            if (_config.FlowConfig.HasEnabledFormats && !tracker.Enabled)
                AdsLog.Warn("未配置广告事件接收器, 本次运行不会保留训练事件. 请检查 AdsConfig.Tracking.");
#if UNITY_5_3_OR_NEWER
            // 在调用 MAX 前保存启动状态, 防止异步初始化期间重复订阅或更换配置.
            _platform = new MaxFullScreenPlatform();
            try
            {
                // 每次启动只绑定一次 Unity 主线程, 所有格式共用本次运行的调度器.
                _scheduler = new Scheduler(context);

                var flow = new AdFlow(
                    _config.FlowConfig,
                    _platform,
                    _platform,
                    _platform.IsReady,
                    model: _config.Model,
                    scheduler: _scheduler,
                    tracker: tracker);
                _pendingFlow = flow;
                UnityEngine.Application.quitting += ResetForPlayMode;
                UnityEngine.Application.focusChanged += OnFocusChanged;
                // 空配置视为初始化完成, 游戏可正常调用两个入口, 无需启动 MAX.
                if (!_config.FlowConfig.HasEnabledFormats)
                {
                    _flow = flow;
                    return true;
                }

                _platform.Initialize(flow, () => StartFlow(flow));
                return true;
            }
            catch (Exception exception)
            {
                AdsLog.Error($"MAX 初始化中断, 释放事件订阅并允许重试. {exception}");
                ReleasePlatform();
                _flow = null;
                return false;
            }
#else
            // 独立 .NET 测试进程使用可单步推进的模拟平台.
            var platform = new SimulatedAdPlatform(context, CancellationToken.None);
            var flow = new AdFlow(_config.FlowConfig, platform, platform, platform.IsReady, _config.Model, tracker: tracker);

            // 先绑定模拟平台的成功事件再发起首轮预加载, 即使同步回调也能找到本轮流程.
            platform.AdLoaded += flow.OnAdLoaded;
            StartFlow(flow);
            return true;
#endif
        }

#if UNITY_5_3_OR_NEWER
        private static bool HasStarted => _platform != null;
#else
        private static bool HasStarted => _flow != null;
#endif

        /// <summary>SDK 就绪后开放业务入口, 分别启动两种格式的首轮加载.</summary>
        /// <param name="flow">已绑定平台的核心流程.</param>
        private static void StartFlow(AdFlow flow)
        {
            // 先发布就绪状态. 某个格式同步加载失败时, 另一个格式仍可独立预加载.
            _flow = flow;
            flow.PreloadOnSdkReady();
        }

        /// <summary>进入关卡时尝试预加载激励, 已在途或就绪时复用原库存.</summary>
        /// <returns>此次实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadRewarded()
        {
            return _flow != null && _flow.TryPreloadRewarded();
        }

        /// <summary>在游戏主线程请求插屏预加载.</summary>
        /// <returns>实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadInterstitial()
        {
            return _flow != null && _flow.TryPreloadInterstitial();
        }

        /// <summary>在指定版位申请展示插屏.</summary>
        /// <param name="placement">调用方提供的业务版位.</param>
        /// <param name="onClose">关闭、被拦截或展示失败时通知一次, 可为空.</param>
        /// <returns>成功发起展示时为 true.</returns>
        /// <param name="context">本次插屏触发时的关卡和对局快照.</param>
        public static bool TryShowInterstitial(string placement, Action onClose = null, AdShowContext? context = null)
        {
            if (_flow != null && !string.IsNullOrWhiteSpace(placement))
            {
                return _flow.TryShowInterstitial(placement, onClose, context);
            }

            return EndUnavailableRequest(placement, onClose);
        }

        /// <summary>点击复活入口时尝试展示激励, 每次点击有各自的结束通知.</summary>
        /// <param name="placement">游戏业务版位, 例如 level_revive.</param>
        /// <param name="onReward">仅在平台发奖时执行一次的游戏操作.</param>
        /// <param name="onClose">关闭、展示失败或点击被拦截时执行一次, 可为空.</param>
        /// <returns>本次成功发起平台展示时为 true.</returns>
        /// <param name="context">本次激励触发时的关卡和对局快照.</param>
        public static bool TryShowRewarded(string placement, Action onReward, Action onClose = null, AdShowContext? context = null)
        {
            // 核心接管有效请求的全部结束路径, 包括无货、重复点击和平台同步关闭后抛错.
            if (_flow != null && !string.IsNullOrWhiteSpace(placement))
            {
                return _flow.TryShowRewarded(placement, onReward, onClose, context);
            }

            return EndUnavailableRequest(placement, onClose);
        }

        /// <summary>未就绪或版位无效时由宿主结束点击, 让游戏立即恢复按钮.</summary>
        /// <param name="placement">本次请求的业务版位.</param>
        /// <param name="onClose">游戏提供的结束通知.</param>
        /// <returns>本次未展示, 返回 false.</returns>
        private static bool EndUnavailableRequest(string placement, Action onClose)
        {
            AdsLog.Warn($"全屏展示未开始, initialized={_flow != null}, placement={placement}.");
            try
            {
                onClose?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"游戏关闭回调异常, placement={placement}. {exception}");
            }

            return false;
        }

        /// <summary>在宿主进入后台前请求尽快写入本地样本.</summary>
        public static void FlushTracking()
        {
            _statistics?.Flush();
            _local?.Flush();
        }

#if UNITY_5_3_OR_NEWER
        /// <summary>恢复焦点后通知已初始化的流程复核广告库存.</summary>
        /// <param name="focused">应用是否已重新获得焦点.</param>
        private static void OnFocusChanged(bool focused)
        {
            if (focused)
                _flow?.OnForeground();
            else
                FlushTracking();
        }

        /// <summary>解除 SDK 和 Unity 静态回调, 允许重新初始化.</summary>
        private static void ReleasePlatform()
        {
            UnityEngine.Application.quitting -= ResetForPlayMode;
            UnityEngine.Application.focusChanged -= OnFocusChanged;
            // 先让等待中和已投递的任务失效, 防止退出后回调操作已释放的平台.
            _scheduler?.Dispose();
            _scheduler = null;

            // 停止备货后再解绑平台回调.
            _pendingFlow?.Dispose();
            _pendingFlow = null;
            _platform?.Dispose();
            _platform = null;
            _statistics?.Dispose();
            _statistics = null;
            _local?.Dispose();
            _local = null;
        }

        /// <summary>每次进入 Play Mode 重置宿主, 兼容关闭 Domain Reload 的编辑器设置.</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlayMode()
        {
            // 新的游戏运行必须重新配置和初始化, 不能沿用上一次运行的库存或游戏回调.
            ReleasePlatform();
            _config = null;
            _flow = null;
        }
#endif
    }
}
