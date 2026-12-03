using System;
using System.Threading;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Adapters.Ads.Unity.Max;
#else
using LSFramework.Ads.Adapters.Ads.Simulated;
#endif
using LSFramework.Ads.Configuration;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Host.Unity
{
    /// <summary>游戏在启动时提供的分格式广告配置.</summary>
    public sealed class AdsConfig
    {
        internal AdFlowConfig FlowConfig { get; }

        /// <summary>按格式设置从基准到高档的单元, 省略的格式停用.</summary>
        /// <param name="rewardedIds">激励单元数组, 下标 0 为基准.</param>
        /// <param name="interstitialIds">插屏单元数组, 下标 0 为基准.</param>
        public AdsConfig(string[] rewardedIds, string[] interstitialIds)
            : this(rewardedIds, interstitialIds, rewardedStartupMode: AdStartupPreloadMode.HighestOnly)
        {
        }

        /// <summary>为已启用的格式分别选择首轮档位, 省略模式时仅请求最高档.</summary>
        /// <param name="rewardedIds">激励单元数组, 下标 0 为基准.</param>
        /// <param name="interstitialIds">插屏单元数组, 下标 0 为基准.</param>
        /// <param name="rewardedStartupMode">激励启动模式.</param>
        /// <param name="interstitialStartupMode">插屏启动模式.</param>
        /// <example><code>
        /// UnityAdsManager.Configure(new AdsConfig(rewardedIds, interstitialIds,
        ///     rewardedStartupMode: AdStartupPreloadMode.BaseAndHighest,
        ///     interstitialStartupMode: AdStartupPreloadMode.HighestOnly));
        /// </code></example>
        public AdsConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null,
            AdStartupPreloadMode rewardedStartupMode = AdStartupPreloadMode.HighestOnly,
            AdStartupPreloadMode interstitialStartupMode = AdStartupPreloadMode.HighestOnly)
        {
            // 启用条件和各档 ID 的校验统一由核心配置处理.
            FlowConfig = new AdFlowConfig(rewardedIds, interstitialIds, rewardedStartupMode, interstitialStartupMode);
        }
    }

    /// <summary>Unity 游戏在主线程调用的激励和插屏入口.</summary>
    public static class UnityAdsManager
    {
        private static AdsConfig _config;
        private static AdFlow _flow;
#if UNITY_5_3_OR_NEWER
        private static MaxFullScreenPlatform _platform;
#endif

        /// <summary>在 Init 前保存游戏配置, 初始化后继续使用该次运行绑定的路由.</summary>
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

#if UNITY_5_3_OR_NEWER
            // 在调用 MAX 前保存启动状态, 防止异步初始化期间重复订阅或更换配置.
            _platform = new MaxFullScreenPlatform();
            try
            {
                var flow = new AdFlow(_config.FlowConfig, _platform, _platform, _platform.IsReady);
                UnityEngine.Application.quitting += ResetForPlayMode;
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
            var flow = new AdFlow(_config.FlowConfig, platform, platform, platform.IsReady);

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
        /// <param name="level">目标档位, 省略时使用最高档.</param>
        /// <returns>此次实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadRewarded(int? level = null)
        {
            return _flow != null && _flow.TryPreloadRewarded(level);
        }

        /// <summary>在游戏主线程请求插屏预加载.</summary>
        /// <param name="level">目标档位, 省略时使用最高档.</param>
        /// <returns>实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadInterstitial(int? level = null)
        {
            return _flow != null && _flow.TryPreloadInterstitial(level);
        }

        /// <summary>在指定版位申请展示插屏.</summary>
        /// <param name="placement">调用方提供的业务版位.</param>
        /// <param name="onClose">关闭、被拦截或展示失败时通知一次, 可为空.</param>
        /// <returns>成功发起展示时为 true.</returns>
        public static bool TryShowInterstitial(string placement, Action onClose = null)
        {
            if (_flow != null && !string.IsNullOrWhiteSpace(placement))
            {
                return _flow.TryShowInterstitial(placement, onClose);
            }

            return EndUnavailableRequest(placement, onClose);
        }

        /// <summary>点击复活入口时尝试展示激励, 每次点击有各自的结束通知.</summary>
        /// <param name="placement">游戏业务版位, 例如 level_revive.</param>
        /// <param name="onReward">仅在平台发奖时执行一次的游戏操作.</param>
        /// <param name="onClose">关闭、展示失败或点击被拦截时执行一次, 可为空.</param>
        /// <returns>本次成功发起平台展示时为 true.</returns>
        public static bool TryShowRewarded(string placement, Action onReward, Action onClose = null)
        {
            // 核心接管有效请求的全部结束路径, 包括无货、重复点击和平台同步关闭后抛错.
            if (_flow != null && !string.IsNullOrWhiteSpace(placement))
            {
                return _flow.TryShowRewarded(placement, onReward, onClose);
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

#if UNITY_5_3_OR_NEWER
        /// <summary>解除 SDK 和 Unity 静态回调, 允许重新初始化.</summary>
        private static void ReleasePlatform()
        {
            UnityEngine.Application.quitting -= ResetForPlayMode;
            _platform?.Dispose();
            _platform = null;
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
