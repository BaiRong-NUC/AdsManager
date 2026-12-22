using System;
using System.Collections.Generic;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Tests.AI.Test.Lifecycle
{
    /// <summary>按逻辑帧推进初始化步骤, 供用例逐帧核对旧 SDK 顺序.</summary>
    internal sealed class ManualFrameScheduler : IFrameScheduler
    {
        private sealed class FrameTask
        {
            internal int DueFrame; // 到期帧号.
            internal Action Callback; // 到期执行的回调.
        }

        private readonly List<FrameTask> _tasks = new List<FrameTask>(); // 等待到期的帧任务.
        private bool _disposed; // 释放后不再接受新任务.

        /// <summary>当前已经推进到的逻辑帧号.</summary>
        internal int CurrentFrame { get; private set; }

        internal bool ThrowAfterEnqueue { get; set; } // 模拟帧任务已写入队列, 但登记调用随后抛出异常.

        /// <summary>登记一个帧任务, 零帧立即执行.</summary>
        /// <param name="frames">等待的非负帧数.</param>
        /// <param name="callback">到期执行的回调.</param>
        public void Schedule(int frames, Action callback)
        {
            if (frames < 0)
                throw new ArgumentOutOfRangeException(nameof(frames));
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));
            if (this._disposed)
                return;

            // 零帧任务属于当前帧, 与 UnityFrameScheduler 的立即执行语义一致.
            if (frames == 0)
            {
                callback();
                return;
            }

            // 保留已登记的任务, 让调用方在故障收尾后仍然收到同一条迟到通知.
            this._tasks.Add(new FrameTask { DueFrame = this.CurrentFrame + frames, Callback = callback });
            if (ThrowAfterEnqueue)
                throw new InvalidOperationException("模拟帧任务登记后抛错.");
        }

        /// <summary>推进指定数量的逻辑帧并按登记顺序执行到期任务.</summary>
        /// <param name="frames">推进的非负帧数.</param>
        internal void Advance(int frames)
        {
            if (frames < 0)
                throw new ArgumentOutOfRangeException(nameof(frames));
            for (var index = 0; index < frames && !this._disposed; index++)
            {
                // 每帧先递增帧号, 再按登记顺序收集到期任务, 回调中新安排的步骤相对当前帧计算.
                this.CurrentFrame++;
                var due = new List<Action>();
                for (var taskIndex = 0; taskIndex < this._tasks.Count;)
                {
                    if (this._tasks[taskIndex].DueFrame <= this.CurrentFrame)
                    {
                        due.Add(this._tasks[taskIndex].Callback);
                        this._tasks.RemoveAt(taskIndex);
                    }
                    else
                    {
                        taskIndex++;
                    }
                }

                foreach (var callback in due)
                    callback();
            }
        }

        /// <summary>清空剩余帧任务.</summary>
        public void Dispose()
        {
            this._disposed = true;
            this._tasks.Clear();
        }
    }

    /// <summary>记录实际加载请求的离线平台实现.</summary>
    internal sealed class LifecycleRecordingLoader : IAdLoader
    {
        /// <summary>按调用顺序记录的格式与单元请求.</summary>
        internal List<(AdFormat Format, string AdUnitId, string LoadId)> Requests { get; } =
            new List<(AdFormat Format, string AdUnitId, string LoadId)>();

        /// <summary>使用独立请求标识便于验证库存回调.</summary>
        public bool ReturnsLoadId => true;

        /// <summary>记录一次平台加载请求, 不触发异步回调.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">广告单元.</param>
        /// <param name="loadId">本次加载标识.</param>
        public void Load(AdFormat format, string adUnitId, string loadId)
        {
            this.Requests.Add((format, adUnitId, loadId));
        }
    }

    /// <summary>只满足展示接口的离线占位实现, 初始化用例不提交展示.</summary>
    internal sealed class LifecycleRecordingPresenter : IAdPresenter
    {
        /// <summary>忽略展示请求, 本次用例只核对预加载时序.</summary>
        /// <param name="session">展示会话.</param>
        public void Show(IAdPresentation session)
        {
        }
    }

    /// <summary>不为初始化时序用例产生事件的空采集器.</summary>
    internal sealed class LifecycleNullEventSink : IAdEventSink
    {
        /// <summary>忽略全部广告事件.</summary>
        /// <param name="adEvent">广告事件.</param>
        public void Track(AdEvent adEvent)
        {
        }
    }

    /// <summary>把真实运行时、模拟平台与可手工推进的时钟组合成初始化测试夹具.</summary>
    internal sealed class InitializationFixture : IDisposable
    {
        private readonly List<(string Name, IReadOnlyDictionary<string, object> Parameters)> _attributionEvents =
            new List<(string Name, IReadOnlyDictionary<string, object> Parameters)>(); // 运行时转交给 Firebase 出口的归因事件.

        /// <summary>按逻辑帧推进 +0/+5/+10 与就绪后 +5 帧的调度器.</summary>
        internal ManualFrameScheduler Frames { get; } = new ManualFrameScheduler();

        /// <summary>控制依赖检查、Remote Config 与 MAX 超时的模拟时钟.</summary>
        internal ManualScheduler Timeouts { get; } = new ManualScheduler();

        /// <summary>可控制结果的 Firebase 假平台.</summary>
        internal SimulatedFirebasePlatform Firebase { get; } = new SimulatedFirebasePlatform(false);

        /// <summary>可控制初始化与归因回调的归因假平台.</summary>
        internal SimulatedAttributionPlatform Attribution { get; } = new SimulatedAttributionPlatform();

        /// <summary>仅接收当前 Banner 视图操作的离线平台.</summary>
        internal SimulatedBannerPlatform Banner { get; } = new SimulatedBannerPlatform();

        /// <summary>记录首轮预加载请求的离线平台.</summary>
        internal LifecycleRecordingLoader Loader { get; } = new LifecycleRecordingLoader();

        /// <summary>与启动流程共用的采集器, 可按原顺序模拟就绪前的后续事件.</summary>
        internal AdTracker Tracker { get; } // 默认出口和自定义出口分别沿用真实组装规则.

        /// <summary>首次版本与后续去重共用的内存键值存储.</summary>
        internal MemoryKeyValueStore Store { get; } // 运行期使用的本地键值存储.

        /// <summary>本次夹具冻结并交给运行时的宿主配置.</summary>
        internal AdsConfig Config { get; } // 用例可在启动前读取冻结结果.

        /// <summary>尚未启动的真实初始化运行时.</summary>
        internal AdSdkRuntime Runtime { get; } // 用例通过 Start 推进帧步骤.

        /// <summary>记录运行时通过 Firebase 出口发出的归因事件.</summary>
        internal IReadOnlyList<(string Name, IReadOnlyDictionary<string, object> Parameters)> AttributionEvents =>
            this._attributionEvents;

        /// <summary>重置模拟 MAX, 组装真实流程与统一运行时, 但不在此阶段启动任何平台.</summary>
        /// <param name="configure">在冻结配置前修改宿主配置的回调, 可为空.</param>
        /// <param name="store">可选的复用键值存储, 为空时创建新的内存存储.</param>
        /// <param name="disposeWhen">模拟宿主在收到指定状态时同步退出.</param>
        internal InitializationFixture(Action<AdsConfig> configure = null, MemoryKeyValueStore store = null,
            Func<AdSdkState, bool> disposeWhen = null)
        {
            MaxSdk.Reset();
            this.Store = store ?? new MemoryKeyValueStore();
            var config = new AdsConfig(
                rewardedIds: new[] { "rv-base" },
                interstitialIds: new[] { "inter-base" });
            config.Attribution.AppToken = "test-adjust-token";
            configure?.Invoke(config);
            this.Config = config;

            // 夹具完成组装后才会发起初始化, 用实例方法捕获生命周期, 避免外层闭包指向被替换的夹具.
            if (disposeWhen != null)
            {
                config.OnStateChanged += state =>
                {
                    if (disposeWhen(state))
                        this.Runtime?.Dispose();
                };
            }

            // 与公开入口一样先绑定接收器, 通过本次运行时的实际状态判断是否允许发送.
            var output = AdTrackingFactory.CreateOutput(
                config, this.Firebase, this.Attribution, this.Store, () => this.Runtime?.State ?? AdSdkState.Empty, out _);
            this.Tracker = output == null ? new AdTracker() : new AdTracker(config.Tracking.UtcNow, output);

            // 使用真实 AdFlow 与合并配置, 让首轮预加载时序和正式入口保持一致.
            var flow = new AdFlow(
                config.BuildFlowConfig(),
                this.Loader,
                new LifecycleRecordingPresenter(),
                (_, _) => false,
                config.Model,
                tracker: this.Tracker);
            this.Runtime = new AdSdkRuntime(
                config,
                flow,
                null,
                new MaxSdkPlatform(),
                this.Firebase,
                this.Attribution,
                this.Frames,
                this.Timeouts,
                this.Store,
                this.Banner,
                output,
                (name, parameters) => this._attributionEvents.Add((name, parameters)));
        }

        /// <summary>按旧 SDK 帧顺序启动本次初始化运行时.</summary>
        internal void Start()
        {
            this.Runtime.Start();
        }

        /// <summary>释放运行时与两个模拟调度器, 并清理模拟 MAX 静态订阅.</summary>
        public void Dispose()
        {
            this.Runtime.Dispose();
            this.Frames.Dispose();
            this.Timeouts.Dispose();
            MaxSdk.Reset();
        }
    }
}
