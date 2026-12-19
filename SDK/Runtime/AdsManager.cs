using System;
using System.Threading;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Storage.Tracking;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Utils.Scheduling;
#else
using LSFramework.Ads.Test.Simulated;
#endif
using LSFramework.Ads.Flow;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Flow.Show;

namespace LSFramework.Ads
{
    /// <summary>Unity 游戏在主线程调用的激励和插屏入口.</summary>
    public static class AdsManager
    {
        private static AdShowContext? _gameContext; // 当前对局, 每次展示独立复制.
        private static AdFlow _flow; // 已开放给游戏调用的广告流程.
        private static AdJsonLinesSink _local; // 宿主退出时排空的本地队列.
        private static AdStatisticsSink _statistics; // 由宿主创建和释放的统计接收器.
        public static IAdStatisticsReader Statistics => _statistics; // 未启用本地统计时为空.
#if UNITY_5_3_OR_NEWER
        private static MaxFullScreenPlatform _platform; // 本次运行订阅 MAX 事件的适配器.
        private static Scheduler _scheduler; // 绑定 Unity 主线程的共享调度器.
        private static AdFlow _pendingFlow; // 从初始化开始持有的流程, 供启动失败或退出时清理.
#endif

        /// <summary>切换对局时更新默认展示信息, 离开关卡时可清空.</summary>
        /// <param name="context">后续展示使用的关卡与对局快照.</param>
        public static void UpdateGameContext(AdShowContext? context)
        {
            _gameContext = context;
        }

        /// <summary>组装平台与广告流程, 等待 MAX 就绪后预加载.</summary>
        /// <param name="config">本次运行的单元和采集配置.</param>
        /// <returns>已启动或已接受启动请求时为 true.</returns>
        public static bool Init(AdsConfig config)
        {
            // 重复进入启动场景时继续使用同一份库存. 配置缺失时允许游戏配置后再试.
            if (HasStarted)
            {
                return true;
            }

            var context = SynchronizationContext.Current;
            if (config == null || context == null)
            {
                AdsLog.Error("初始化失败, 请在 Unity 主线程调用 Init(config).");
                return false;
            }

            // 先接入采集, 保留首轮决策和 SDK 首次就绪时的加载.
            var flowConfig = config.BuildFlowConfig();
            var model = config.ResolveModel(flowConfig, EcpmModelAsset.Read);
            var tracker = config.Tracking.Create(out _local, out _statistics);
            flowConfig.Statistics = _statistics;
            // 统计、调试文件和广告出口均可独立关闭.
            if (flowConfig.HasEnabledFormats && !tracker.Enabled)
                AdsLog.Warn("未配置广告事件接收器, 本次运行不会保留广告事件. 请检查 AdsConfig.Tracking.");
#if UNITY_5_3_OR_NEWER
            // 在调用 MAX 前保存启动状态, 防止异步初始化期间重复订阅或更换配置.
            _platform = new MaxFullScreenPlatform();
            try
            {
                // 每次启动只绑定一次 Unity 主线程, 所有格式共用本次运行的调度器.
                _scheduler = new Scheduler(context);

                var flow = new AdFlow(
                    flowConfig,
                    _platform,
                    _platform,
                    _platform.IsReady,
                    model: model,
                    scheduler: _scheduler,
                    tracker: tracker);
                _pendingFlow = flow;
                UnityEngine.Application.quitting += ResetForPlayMode;
                UnityEngine.Application.focusChanged += OnFocusChanged;
                // 空配置视为初始化完成, 游戏可正常调用两个入口, 无需启动 MAX.
                if (!flowConfig.HasEnabledFormats)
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
            // 离线平台及其生命周期放在 Test/Simulated, 仍复用同一个公开初始化与备货入口.
            StartFlow(SimulatedAdPlatform.CreateFlow(context, flowConfig, model, tracker));
            return true;
#endif
        }

#if UNITY_5_3_OR_NEWER
        private static bool HasStarted => _platform != null;
#else
        private static bool HasStarted => _flow != null;

        /// <summary>模拟退出运行, 先取消在途需求再释放本地接收器, 供下次离线初始化恢复.</summary>
        internal static void StopSimulation()
        {
            _flow?.Dispose();
            _flow = null;
            _statistics?.Dispose();
            _statistics = null;
            _local?.Dispose();
            _local = null;
            _gameContext = null;
            SimulatedAdPlatform.FlowFactory = null;
        }
#endif

        /// <summary>SDK 就绪后开放业务入口, 分别启动两种格式的首轮加载.</summary>
        /// <param name="flow">已绑定平台的核心流程.</param>
        private static void StartFlow(AdFlow flow)
        {
            // 先发布就绪状态. 某个格式同步加载失败时, 另一个格式仍可独立预加载.
            _flow = flow;
            flow.PreloadOnSdkReady();
        }

        /// <summary>从主线程预览插屏是否可展示, 仅供游戏安排提示动画. 真正展示时再次选库存.</summary>
        /// <returns>全屏空闲且插屏的基准或梯度经平台确认可用时为真.</returns>
        public static bool IsInterstitialReady() => _flow?.IsReady(AdFormat.INTER) == true;

        /// <summary>从主线程预览激励库存, 重复查询不会触发加载、展示机会或发奖.</summary>
        /// <returns>全屏空闲且激励的基准或梯度经平台确认可用时为真.</returns>
        public static bool IsRewardedReady() => _flow?.IsReady(AdFormat.REWARDED) == true;

        /// <summary>游戏自行展示全屏广告前在主线程申请占用, 与 SDK 插屏和激励互斥.</summary>
        /// <param name="lease">成功时由游戏在关闭、失败或放弃展示时调用 Dispose 的凭据. 失败时为空.</param>
        /// <returns>已初始化且本次取得全屏权时为真.</returns>
        public static bool TryAcquireExternalFullScreen(out IDisposable lease)
        {
            lease = _flow?.AcquireExternalFullScreen();
            return lease != null;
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
            if (!string.IsNullOrWhiteSpace(placement))
            {
                // 初始化已经受理时, 由持有采集器的待启动流程记录本次被拦截的展示机会.
                if (_flow != null)
                    return _flow.TryShowInterstitial(placement, onClose, context ?? _gameContext);
#if UNITY_5_3_OR_NEWER
                _pendingFlow?.RejectDuringStartup(AdFormat.INTER, placement, context ?? _gameContext);
#endif
            }

            return EndUnavailableRequest(placement, onClose);
        }

        /// <summary>点击复活入口时尝试展示激励, 每次点击有各自的结束通知.</summary>
        /// <param name="placement">游戏业务版位, 例如 level_revive.</param>
        /// <param name="onReward">仅在平台发奖时执行一次的游戏操作.</param>
        /// <param name="onClose">关闭、展示失败或点击被拦截时执行一次, 可为空.</param>
        /// <returns>本次成功发起平台展示时为 true.</returns>
        /// <param name="context">本次激励触发时的关卡和对局快照.</param>
        /// <param name="rewardType">本次奖励类型, 传入时覆盖快照中的值, 不修改默认对局.</param>
        public static bool TryShowRewarded(string placement, Action onReward, Action onClose = null,
            AdShowContext? context = null, string rewardType = null)
        {
            // 核心接管有效请求的全部结束路径, 包括无货、重复点击和平台同步关闭后抛错.
            if (!string.IsNullOrWhiteSpace(placement))
            {
                // 在请求时复制对局, 单次奖励类型不能影响下一次点击.
                var snapshot = context ?? _gameContext;
                if (rewardType != null)
                {
                    var current = snapshot.GetValueOrDefault();
                    current.RewardType = rewardType;
                    snapshot = current;
                }

                // 只有就绪流程接管游戏回调, 启动中的请求仍由入口结束一次.
                if (_flow != null)
                    return _flow.TryShowRewarded(placement, onReward, onClose, snapshot);
#if UNITY_5_3_OR_NEWER
                _pendingFlow?.RejectDuringStartup(AdFormat.REWARDED, placement, snapshot);
#endif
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
            // 退出或初始化失败后不再保留上一轮游戏的授权回调.
            FirebaseReporter.Shared = null;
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

        /// <summary>进入 Play Mode 或退出应用时释放静态订阅, 防止关闭 Domain Reload 后重复接收回调.</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlayMode()
        {
            // 新的游戏运行必须重新配置和初始化, 不能沿用上一次运行的库存或游戏回调.
            ReleasePlatform();
            _gameContext = null;
            _flow = null;
        }
#endif
    }
}
