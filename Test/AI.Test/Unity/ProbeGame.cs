using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Firebase;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>通过公开游戏入口接入真实 SDK, 只用本地广告模拟器、临时统计目录和内存点位.</summary>
    internal sealed class ProbeGame : IDisposable
    {
        private readonly SynchronizationContext _original = SynchronizationContext.Current; // 用例结束时恢复原线程上下文.
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProbeGame-"); // 单个模拟安装的统计目录.
        internal AdsConfig Config { get; } = new(); // 初始化前按用例配置两种格式.
        internal RecordingAdLoader Loader { get; } = new(); // 记录实际发出的加载请求.
        internal RecordingAdPresenter Presenter { get; } = new(); // 由场景按实际顺序回放平台通知.
        internal Func<AdFormat, string, bool> IsReady { private get; set; } = (_, _) => true; // 模拟平台复核时库存是否过期.
        internal ManualScheduler Clock { get; } = new(); // 单步推进到期和维护任务.
        internal GameContext MainThread { get; } = new(); // 主线程何时采用异步结果由用例决定.
        internal List<(string Name, IReadOnlyDictionary<string, object> Data)> Rows { get; } = new(); // 默认点位映射的本地接收结果.
        internal string Country { get; set; } = "United States"; // 动态国家特征.
        internal int Reads { get; private set; } // 检查每轮宿主只读一次.
        internal AdFlow Flow { get; private set; } // 仅用于模拟平台向当前流程回调.

        /// <summary>模拟 Unity 主线程, 提供可跨模拟重启恢复的分格式存档.</summary>
        internal ProbeGame()
        {
            SynchronizationContext.SetSynchronizationContext(MainThread);
            // 从 UTC 午夜前 15 分钟开始, 首次冷却就能跨日. 重启沿用同一安装的时间与文件.
            var start = new DateTimeOffset(2026, 12, 14, 23, 45, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            Config.Tracking.UtcNow = () => start + (long)Clock.Elapsed.TotalMilliseconds;
            Config.Tracking.LocalFiles = false;
            Config.Tracking.StatisticsStore = new AdStatisticsFileStore(this._directory.FullName);
            Config.Tracking.Sink = new FirebaseEventSink((name, row) => Rows.Add((name, row)));
            Config.ModelContext = () => new AdModelContext { Country = Country, SessionSeconds = ++Reads };
        }

        /// <summary>使用美国插屏预设和独立的模拟激励单元, 让两个格式能在相同分界下分别触发上探.</summary>
        internal void ConfigureBothFormats()
        {
            Config.UseUsInterstitialExperiment();
            Config.RewardedIds = ["rv-base", "rv-p5", "rv-p15", "rv-p25", "rv-p35", "rv-p45",
                "rv-p55", "rv-p65", "rv-p75", "rv-p85", "rv-p95"];
            Config.RewardedBoundaries = Config.InterstitialBoundaries;
            Config.RewardedProbe.Enabled = true;
            Config.RewardedProbe.ConfirmAscendingFloors = country => country == "US";
        }

        /// <summary>从初始化使用的配置取出指定格式的单元, 下标 0 为 Base, 1 至 10 依次为十个梯度.</summary>
        /// <param name="format">本次核对的广告格式.</param>
        /// <returns>按档位升序排列的单元列表.</returns>
        internal string[] Units(AdFormat format) =>
            format == AdFormat.INTER ? Config.InterstitialIds : Config.RewardedIds;

        /// <summary>按游戏实际调用顺序启动一次, 重复初始化不得重复首轮请求.</summary>
        internal void Start()
        {
            SimulatedAdPlatform.FlowFactory = Bind;
            TestAssert.That(AdsManager.Init(Config) && AdsManager.Init(Config), "模拟游戏公开入口启动失败.");
        }

        /// <summary>绑定模拟平台, 记录供后续回放的实际流程对象.</summary>
        /// <param name="config">由 AdsConfig 解析的配置.</param>
        /// <param name="model">可选模型.</param>
        /// <param name="tracker">由初始化创建的接收器.</param>
        /// <returns>本轮 SDK 共用流程.</returns>
        private AdFlow Bind(AdFlowConfig config, AdTierModel model, AdTracker tracker)
        {
            // 每次复核都观察平台当时的状态, 便于模拟提示动画期间库存过期或平台恢复.
            Flow = new AdFlow(config, Loader, Presenter, (format, id) => IsReady(format, id), model, Clock, tracker);
            return Flow;
        }

        /// <summary>按当前格式取最近一次选档点位, 避免双格式启动时按位置推断.</summary>
        /// <param name="format">广告格式.</param>
        /// <returns>当前格式最新一次正式决策的远程参数.</returns>
        internal IReadOnlyDictionary<string, object> Decision(AdFormat format) =>
            Rows.Last(item => item.Name == "ls_ad_decision" && Equals(item.Data["ad_format"], format.ToString())).Data;

        /// <summary>只给已真实请求的单元投递加载结果, 随后通过公开入口完成一次展示与结算.</summary>
        /// <param name="format">要展示的格式.</param>
        /// <param name="unit">预期的目标单元.</param>
        /// <param name="ecpm">本次确认展示的实际美元 eCPM.</param>
        internal void Play(AdFormat format, string unit, double ecpm)
        {
            var request = Loader.Requests.Last(item => item.Format == format);
            TestAssert.That(request.AdUnitId == unit, $"实际请求单元错误, expected={unit}, actual={request.AdUnitId}.");
            Flow.OnAdLoaded(format, unit);

            // 申请展示后由模拟器依次确认、结算、关闭, 每次关闭才允许发起下一轮.
            var session = Show(format);
            TestAssert.That(session.AdUnitId == unit, "展示未按预期选中已加载单元.");
            session.OnDisplayed();
            session.OnRevenuePaid(ecpm / 1000, "Test", "exact");
            session.OnAdClosed();
        }

        /// <summary>从游戏展示入口取得本次实际提交的会话, 由调用方决定平台回调时序.</summary>
        /// <param name="format">本次点击的广告格式.</param>
        /// <param name="onResult">激励请求的唯一结果通知.</param>
        /// <param name="close">插屏请求的结束通知.</param>
        /// <param name="rewardType">本次激励的用途, 插屏忽略.</param>
        /// <returns>新提交给本地模拟平台的唯一会话.</returns>
        internal IAdPresentation Show(AdFormat format, Action<AdShowResult> onResult = null, Action close = null, string rewardType = null)
        {
            var count = Presenter.Requests.Count;
            var accepted = format == AdFormat.INTER
                ? AdsManager.TryShowInterstitial("GameWin", close)
                : AdsManager.TryShowRewarded("Revive", onResult, rewardType: rewardType);
            TestAssert.That(accepted && Presenter.Requests.Count == count + 1 && Presenter.Requests.Last().Format == format,
                $"展示未按预期提交, format={format}.");
            return Presenter.Requests.Last();
        }

        /// <summary>释放模拟广告与存储, 仅删除当前测试创建的统计文件和空目录.</summary>
        public void Dispose()
        {
            AdsManager.StopSimulation();
            Clock.Dispose();
            SynchronizationContext.SetSynchronizationContext(this._original);
            File.Delete(Path.Combine(this._directory.FullName, "INTER.json"));
            File.Delete(Path.Combine(this._directory.FullName, "REWARDED.json"));
            this._directory.Delete();
        }
    }
}
