using System;
using System.Threading;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;
#if UNITY_5_3_OR_NEWER
using System.Threading.Tasks;
using LSFramework.Ads.Platform.Adjust;
using LSFramework.Ads.Platform.Firebase;
#else
using LSFramework.Ads.Test.Simulated;
#endif

namespace LSFramework.Ads
{
    /// <summary>Unity 主线程的广告初始化、插屏、激励、Banner、状态与对局入口.</summary>
    public static class AdsManager
    {
        private static AdShowContext? _gameContext; // 当前对局, 每次展示独立复制.
        private static AdSdkRuntime _runtime; // 本次运行统一管理 Firebase、Adjust、MAX 与广告流程.
        private static AdJsonLinesSink _local; // 宿主退出时排空的本地队列.
        private static AdStatisticsSink _statistics; // 由宿主创建和释放的统计接收器.
#if UNITY_5_3_OR_NEWER
        private static Scheduler _timeoutScheduler; // 绑定 Unity 主线程的超时调度器.
#endif

        /// <summary>当前初始化、Remote Config 与平台就绪状态的不可变快照.</summary>
        public static AdSdkState State => _runtime?.State ?? AdSdkState.Empty;

        /// <summary>未启用本地统计时为空.</summary>
        public static IAdStatisticsReader Statistics => _statistics;

        /// <summary>切换对局时更新默认展示信息, 离开关卡时可清空.</summary>
        /// <param name="context">后续展示使用的关卡与对局快照.</param>
        public static void UpdateGameContext(AdShowContext? context)
        {
            _gameContext = context;
        }

        /// <summary>组装配置、平台适配器与统一运行时, 按固定帧顺序启动初始化.</summary>
        /// <param name="config">本次运行的广告单元、平台与采集配置.</param>
        /// <returns>已受理启动请求或已经启动时为 true, 配置无效或组装异常时为 false.</returns>
        public static bool Init(AdsConfig config)
        {
            // 重复进入启动场景时继续使用同一份运行时与库存. 配置缺失时允许修正后重试.
            if (HasStarted)
                return true;

            var context = SynchronizationContext.Current;
            if (config == null || context == null)
            {
                AdsLog.Error("初始化失败, 请在 Unity 主线程调用 Init(config).");
                return false;
            }

#if UNITY_5_3_OR_NEWER
            return StartUnity(config, context);
#else
            return StartSimulation(config, context);
#endif
        }

        /// <summary>验证是否已有运行时, 防止重复订阅或并发创建第二份库存.</summary>
        private static bool HasStarted => _runtime != null;

#if UNITY_5_3_OR_NEWER
        /// <summary>等待 Unity 下一帧, 让 MAX 有机会投递晚于关闭的奖励通知.</summary>
        /// <returns>在 Unity 主线程恢复的单帧等待任务.</returns>
        private static async Task NextFrameAsync() => await UnityEngine.Awaitable.NextFrameAsync();
#endif

        /// <summary>当前全屏展示正在占用库存或等待补奖, Banner 与此状态独立.</summary>
        public static bool IsFullScreenBusy => _runtime?.ActiveFlow?.IsFullScreenBusy == true;

        /// <summary>从主线程预览插屏是否可展示, 仅供游戏安排提示动画. 真正展示时再次选库存.</summary>
        /// <returns>MAX 已开放流程且插屏基准或梯度经平台确认可用时为真.</returns>
        public static bool IsInterstitialReady() => _runtime?.ActiveFlow?.IsReady(AdFormat.INTER) == true;

        /// <summary>从主线程预览激励库存, 重复查询不会触发加载、展示机会或发奖.</summary>
        /// <returns>MAX 已开放流程且激励基准或梯度经平台确认可用时为真.</returns>
        public static bool IsRewardedReady() => _runtime?.ActiveFlow?.IsReady(AdFormat.REWARDED) == true;

        /// <summary>进入关卡时尝试预加载激励, 已在途或就绪时复用原库存.</summary>
        /// <returns>此次实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadRewarded()
        {
            return _runtime?.ActiveFlow?.TryPreloadRewarded() == true;
        }

        /// <summary>在游戏主线程请求插屏预加载.</summary>
        /// <returns>实际发出新加载请求时为 true.</returns>
        public static bool TryPreloadInterstitial()
        {
            return _runtime?.ActiveFlow?.TryPreloadInterstitial() == true;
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
                // MAX 已开放活动流程时进入库存选择, 否则记录启动期拦截的机会.
                var active = _runtime?.ActiveFlow;
                if (active != null)
                    return active.TryShowInterstitial(placement, onClose, context ?? _gameContext);
#if UNITY_5_3_OR_NEWER
                _runtime?.PendingFlow?.RejectDuringStartup(AdFormat.INTER, placement, context ?? _gameContext);
#endif
            }

            return EndUnavailableRequest(placement, _ => onClose?.Invoke());
        }

        /// <summary>尝试展示激励, 在本次请求结束时交付一次最终结果.</summary>
        /// <param name="placement">游戏业务版位, 例如 level_revive.</param>
        /// <param name="onResult">收到 Rewarded 才发奖, Dismissed 表示中途关闭, Failed 表示拦截或失败. 允许同步回调.</param>
        /// <param name="context">本次激励触发时的关卡和对局快照.</param>
        /// <param name="rewardType">本次奖励类型, 传入时覆盖快照中的值, 不修改默认对局.</param>
        /// <returns>平台 Show 正常返回时为 true. 发奖与恢复界面均以 onResult 为准.</returns>
        public static bool TryShowRewarded(string placement, Action<AdShowResult> onResult,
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

                // 只有 MAX 已开放活动流程时才能进入库存选择和展示状态机.
                var active = _runtime?.ActiveFlow;
                if (active != null)
                    return active.TryShowRewarded(placement, onResult, snapshot);
#if UNITY_5_3_OR_NEWER
                _runtime?.PendingFlow?.RejectDuringStartup(AdFormat.REWARDED, placement, snapshot);
#endif
            }

            return EndUnavailableRequest(placement, onResult);
        }

        /// <summary>未就绪、启动中或版位无效时由宿主结束点击, 让游戏立即恢复按钮.</summary>
        /// <param name="placement">本次请求的业务版位.</param>
        /// <param name="onResult">本次请求的结束通知.</param>
        /// <returns>本次未展示, 返回 false.</returns>
        private static bool EndUnavailableRequest(string placement, Action<AdShowResult> onResult)
        {
            AdsLog.Warn($"全屏展示未开始, started={HasStarted}, maxReady={State.MaxReady}, placement={placement}.");
            AdShowSession.NotifyResult(onResult, placement, AdShowResult.Failed);
            return false;
        }

        /// <summary>独立 Banner 当前是否已展示.</summary>
        public static bool IsBannerShowing => _runtime?.Banner?.IsShowing == true;

        /// <summary>游戏布局应预留的高度, 未配置时为 0.</summary>
        public static float BannerHeight => _runtime?.Banner?.Height ?? 0f;

        /// <summary>提交 Banner 显示意图, 未完成加载时等待当前请求.</summary>
        /// <returns>视图已创建且显示请求受理时为真.</returns>
        public static bool ShowBanner() => _runtime?.Banner?.Show() == true;

        /// <summary>撤回显示意图并停止 Banner 刷新, 重复调用安全.</summary>
        public static void HideBanner() => _runtime?.Banner?.Hide();

        /// <summary>在宿主进入后台前请求尽快写入本地样本.</summary>
        public static void FlushTracking()
        {
            _statistics?.Flush();
            _local?.Flush();
        }

#if UNITY_5_3_OR_NEWER
        /// <summary>组装 Unity 平台适配器与真实运行时, 启动后由生命周期按帧推进第三方初始化.</summary>
        /// <param name="config">已通过入口校验的宿主配置.</param>
        /// <param name="context">Unity 主线程同步上下文.</param>
        /// <returns>启动步骤完成并受理请求时为 true.</returns>
        private static bool StartUnity(AdsConfig config, SynchronizationContext context)
        {
            Scheduler timeoutScheduler = null;
            UnityFrameScheduler frameScheduler = null;
            MaxFullScreenPlatform platform = null;
            AdFlow flow = null;
            AdSdkRuntime runtime = null;
            try
            {
                // 先创建本次运行的采集器和流程, 保留首轮决策和 SDK 首次就绪时的加载.
                var flowConfig = config.BuildFlowConfig();
                var model = config.ResolveModel(flowConfig, EcpmModelAsset.Read);
                var store = new PlayerPrefsKeyValueStore();
                var firebase = new FirebasePlatform();
                var attribution = new AdjustPlatform();
                var adSink = AdTrackingFactory.CreateOutput(config, firebase, attribution, store, () => State, out var reporter);
                var tracker = AdTrackingFactory.Create(config.Tracking, adSink, out _local, out _statistics);
                flowConfig.Statistics = _statistics;
                if (flowConfig.HasEnabledFormats && !tracker.Enabled)
                    AdsLog.Warn("未配置广告事件接收器, 本次运行不会保留广告事件. 请检查 AdsConfig.Tracking.");

                // 每个平台只创建一次适配器, 厂商初始化顺序由 AdSdkRuntime 统一管理.
                timeoutScheduler = new Scheduler(context);
                frameScheduler = new UnityFrameScheduler();
                platform = new MaxFullScreenPlatform(NextFrameAsync, config.Tracking.UtcNow);
                flow = new AdFlow(flowConfig, platform, platform, platform.IsReady, model, timeoutScheduler, tracker);
                platform.Bind(flow);
                runtime = new AdSdkRuntime(
                    config,
                    flow,
                    platform,
                    new MaxSdkPlatform(),
                    firebase,
                    attribution,
                    frameScheduler,
                    timeoutScheduler,
                    store,
                    new MaxBannerPlatform(),
                    adSink as IBannerRevenueSink,
                    FirebaseReporter.LogEvent);

                // 先发布运行时再绑定游戏主动埋点, 回调发生时可读取本次初始化状态.
                _runtime = runtime;
                _timeoutScheduler = timeoutScheduler;
                reporter.AttributionEvent = runtime.TrackAttributionEvent;
                FirebaseReporter.Shared = reporter;
                UnityEngine.Application.quitting += ResetForPlayMode;
                UnityEngine.Application.focusChanged += OnFocusChanged;
                runtime.Start();
                return true;
            }
            catch (Exception exception)
            {
                // 任一步骤抛错时完整释放本轮资源并允许游戏修正配置后重试.
                AdsLog.Error($"SDK 初始化组装中断, 释放本轮资源并允许重试. {exception}");
                ReleaseUnityResources(runtime, timeoutScheduler, frameScheduler, platform, flow);
                return false;
            }
        }

        /// <summary>恢复焦点后通知已开放流程复核广告库存, 失焦时先排空本地样本.</summary>
        /// <param name="focused">应用是否已重新获得焦点.</param>
        private static void OnFocusChanged(bool focused)
        {
            if (focused)
                _runtime?.ActiveFlow?.OnForeground();
            else
                FlushTracking();
        }

        /// <summary>进入 Play Mode 或退出应用时释放静态订阅, 防止关闭 Domain Reload 后重复接收回调.</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlayMode()
        {
            ReleaseUnityResources(_runtime, _timeoutScheduler, null, null, null);
        }

        /// <summary>按资源归属释放本轮 Unity 运行时, 并隔离单个释放步骤的异常.</summary>
        /// <param name="runtime">已创建的统一运行时, 可为空.</param>
        /// <param name="timeoutScheduler">本次创建的超时调度器, 可为空.</param>
        /// <param name="frameScheduler">尚未交给运行时的帧调度器, 可为空.</param>
        /// <param name="platform">尚未交给运行时的全屏平台, 可为空.</param>
        /// <param name="flow">尚未交给运行时的广告流程, 可为空.</param>
        private static void ReleaseUnityResources(
            AdSdkRuntime runtime,
            Scheduler timeoutScheduler,
            IFrameScheduler frameScheduler,
            IDisposable platform,
            IDisposable flow)
        {
            // 先解除 Unity 和公共埋点入口, 防止释放过程中迟到回调再次进入本轮状态机.
            UnityEngine.Application.quitting -= ResetForPlayMode;
            UnityEngine.Application.focusChanged -= OnFocusChanged;
            FirebaseReporter.Shared = null;
            _runtime = null;
            _timeoutScheduler = null;
            _gameContext = null;

            // 运行时创建成功后由其统一释放流程、平台与帧调度器, 否则清理局部资源.
            if (runtime != null)
            {
                DisposeSafely(runtime, "广告运行时");
            }
            else
            {
                DisposeSafely(frameScheduler, "帧调度器");
                DisposeSafely(flow, "广告流程");
                DisposeSafely(platform, "全屏平台");
            }

            // 超时调度器和采集器独立于运行时, 按反向依赖顺序释放.
            DisposeSafely(timeoutScheduler, "超时调度器");
            DisposeSafely(_statistics, "统计接收器");
            DisposeSafely(_local, "本地采集器");
            _statistics = null;
            _local = null;
        }
#else
        /// <summary>组装离线模拟平台与统一运行时, 让离线入口仍复用真实生命周期和流程代码.</summary>
        /// <param name="config">已通过入口校验的宿主配置.</param>
        /// <param name="context">离线测试的主线程同步上下文.</param>
        /// <returns>启动步骤完成并受理请求时为 true.</returns>
        private static bool StartSimulation(AdsConfig config, SynchronizationContext context)
        {
            AdFlow flow = null;
            ImmediateFrameScheduler frameScheduler = null;
            AdSdkRuntime runtime = null;
            try
            {
                // 离线默认使用同步帧展开, 保持既有入口在 Init 内发起首轮加载的行为.
                var flowConfig = config.BuildFlowConfig();
                var model = config.ResolveModel(flowConfig, EcpmModelAsset.Read);
                var store = new MemoryKeyValueStore();
                var firebase = new SimulatedFirebasePlatform();
                var attribution = new SimulatedAttributionPlatform();
                var adSink = AdTrackingFactory.CreateOutput(config, firebase, attribution, store, () => State, out var reporter);
                var tracker = AdTrackingFactory.Create(config.Tracking, adSink, out _local, out _statistics);
                flowConfig.Statistics = _statistics;
                if (flowConfig.HasEnabledFormats && !tracker.Enabled)
                    AdsLog.Warn("未配置广告事件接收器, 本次运行不会保留广告事件. 请检查 AdsConfig.Tracking.");

                flow = SimulatedAdPlatform.CreateFlow(context, flowConfig, model, tracker);
                frameScheduler = new ImmediateFrameScheduler();
                runtime = new AdSdkRuntime(
                    config,
                    flow,
                    null,
                    new MaxSdkPlatform(),
                    firebase,
                    attribution,
                    frameScheduler,
                    null,
                    store,
                    new SimulatedBannerPlatform(),
                    adSink as IBannerRevenueSink,
                    FirebaseReporter.LogEvent);
                _runtime = runtime;
                reporter.AttributionEvent = runtime.TrackAttributionEvent;
                FirebaseReporter.Shared = reporter;
                runtime.Start();
                return true;
            }
            catch (Exception exception)
            {
                AdsLog.Error($"离线 SDK 初始化中断, 释放本轮资源并允许重试. {exception}");
                if (runtime != null)
                {
                    DisposeSafely(runtime, "广告运行时");
                }
                else
                {
                    DisposeSafely(frameScheduler, "帧调度器");
                    DisposeSafely(flow, "广告流程");
                }

                DisposeSafely(_statistics, "统计接收器");
                DisposeSafely(_local, "本地采集器");
                FirebaseReporter.Shared = null;
                _runtime = null;
                _statistics = null;
                _local = null;
                _gameContext = null;
                return false;
            }
        }

        /// <summary>模拟退出运行, 先释放统一运行时再清理本地接收器和模拟平台静态钩子.</summary>
        internal static void StopSimulation()
        {
            var runtime = _runtime;
            FirebaseReporter.Shared = null;
            _runtime = null;
            if (runtime != null)
                DisposeSafely(runtime, "广告运行时");
            DisposeSafely(_statistics, "统计接收器");
            DisposeSafely(_local, "本地采集器");
            _statistics = null;
            _local = null;
            _gameContext = null;
            SimulatedAdPlatform.FlowFactory = null;
            MaxSdk.Reset();
        }
#endif

        /// <summary>释放单个资源并隔离异常, 保证退出时其余资源仍能继续释放.</summary>
        /// <param name="resource">待释放资源, 可为空.</param>
        /// <param name="name">日志中的资源名称.</param>
        private static void DisposeSafely(IDisposable resource, string name)
        {
            if (resource == null)
                return;

            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"释放 {name} 异常, 继续清理其他资源. {exception}");
            }
        }
    }
}
