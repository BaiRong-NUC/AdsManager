using System;
using System.Threading;
using LSFramework.Ads.Adapters.Ads.Simulated;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Host.Unity
{
    /// <summary>游戏在启动时提供的激励广告配置.</summary>
    public sealed class AdsConfig
    {
        internal AdFlowConfig FlowConfig { get; }

        /// <summary>指定激励广告优先加载的目标单元和加载失败时使用的兜底单元.</summary>
        /// <param name="rewardedTargetId">目标激励广告单元 ID.</param>
        /// <param name="rewardedFallbackId">与目标不同的兜底激励广告单元 ID.</param>
        public AdsConfig(string rewardedTargetId, string rewardedFallbackId)
        {
            // 游戏提供两个 ID, 创建流程配置时即完成校验.
            FlowConfig = new AdFlowConfig(rewardedTargetId, rewardedFallbackId);
        }
    }

    /// <summary>Unity 游戏的广告入口. 所有调用均从游戏主线程发起, 当前版本使用模拟平台.</summary>
    public static class UnityAdsManager
    {
        private static AdsConfig _config;
        private static AdFlow _flow;

        /// <summary>在 Init 前保存游戏配置, 初始化后继续使用该次运行绑定的路由.</summary>
        /// <param name="config">游戏提供的广告单元配置.</param>
        public static void Configure(AdsConfig config)
        {
            // 已开始运行时保留原会话和库存, 防止场景切换意外替换单元.
            if (_flow != null)
            {
                AdsLog.Warn("已初始化, 忽略重复的广告配置.");
                return;
            }

            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        /// <summary>组装模拟广告平台和核心, 并启动首轮激励预加载.</summary>
        /// <returns>初始化完成或已初始化时为 true, 缺少配置或主线程上下文时为 false.</returns>
        public static bool Init()
        {
            // 重复进入启动场景时继续使用同一份库存. 配置缺失时允许游戏配置后再试.
            if (_flow != null)
            {
                return true;
            }

            var context = SynchronizationContext.Current;
            if (_config == null || context == null)
            {
                AdsLog.Error("初始化失败, 请先 Configure 并在 Unity 主线程调用 Init.");
                return false;
            }

            // 使用本轮 Play Mode 的退出信号隔离旧回调. 普通 .NET 进程由调用方驱动同步上下文.
#if UNITY_6000_0_OR_NEWER
            var exitToken = UnityEngine.Application.exitCancellationToken;
#else
            var exitToken = CancellationToken.None;
#endif
            var platform = new SimulatedAdPlatform(context, exitToken);
            var flow = new AdFlow(_config.FlowConfig, platform, platform, platform.IsReady);

            // 先绑定模拟平台的成功事件再发起首轮预加载, 即使同步回调也能找到本轮流程.
            platform.AdLoaded += flow.OnAdLoaded;
            flow.TryPreloadRewarded();

            // 首次请求成功发出后才发布入口, 调度抛错时下次 Init 仍可重新初始化.
            _flow = flow;
            return true;
        }

        /// <summary>进入关卡时尝试预加载激励, 已在途或就绪时复用原库存.</summary>
        /// <returns>此次实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadRewarded()
        {
            return _flow != null && _flow.TryPreloadRewarded();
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

            // 未初始化或版位无效时由宿主结束点击, 让游戏可以立即恢复按钮.
            AdsLog.Warn($"激励展示未开始, initialized={_flow != null}, placement={placement}.");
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

#if UNITY_6000_0_OR_NEWER
        /// <summary>每次进入 Play Mode 重置宿主, 兼容关闭 Domain Reload 的编辑器设置.</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlayMode()
        {
            // 新的游戏运行必须重新配置和初始化, 不能沿用上一次运行的库存或游戏回调.
            _config = null;
            _flow = null;
        }
#endif
    }
}
