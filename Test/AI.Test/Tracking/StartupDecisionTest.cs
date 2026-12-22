using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Lifecycle;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking.Analytics;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>使用本地平台回放 Ant 的托管启动顺序, 按决策标识核对摘要、快照和实际发单.</summary>
    internal static class StartupDecisionTest
    {
        /// <summary>Firebase 先就绪时, 两种格式在首载帧各采用一次决策, 插屏使用 MAX 发布的国家码.</summary>
        internal static void ReadyBeforeLoad()
        {
            // 模拟 Ant 的激励单 Base 和插屏梯度. 构造期间或 MAX 发布前读取宿主只能拿到 UNKNOWN.
            var country = "UNKNOWN";
            var reads = 0;
            using var fixture = new InitializationFixture(config =>
            {
                config.Revenue = new AdRevenueConfig();
                config.InterstitialIds = ["inter-base", "inter-target"];
                config.OnStateChanged = state => country = state.CountryCode;
                config.ModelContext = () => new AdModelContext { Country = country, SessionSeconds = ++reads };
                config.Model = _ => Task.FromResult<double?>(5);
            });
            MaxSdk.Initialized = false;
            MaxSdk.AutoCompleteInitialization = false;
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            fixture.Frames.Advance(10);
            TestAssert.That(reads == 0 && fixture.Tracker.LastSequence == 0 && fixture.Loader.Requests.Count == 0,
                "MAX 尚未就绪时已经读取输入、发布决策或请求广告.");

            // 模拟异步就绪. 前四帧只更新国家码, 第五帧才允许正式采用决策并提交请求.
            MaxSdk.CompleteInitialization();
            fixture.Frames.Advance(4);
            TestAssert.That(country == "US" && reads == 0 && fixture.Tracker.LastSequence == 0,
                "首轮选档未等到预加载帧.");
            fixture.Frames.Advance(1);
            fixture.Runtime.ActiveFlow.PreloadOnSdkReady();
            var events = fixture.Firebase.Events;
            var decisions = events.Where(item => item.Name == "ls_ad_decision").ToArray();
            var snapshots = events.Where(item => item.Name == "ls_ad_snapshot").ToArray();
            var requests = events.Where(item => item.Name == "ls_ad_request").ToArray();
            TestAssert.That(reads == 1 && decisions.Length == 2 && snapshots.Length == 2 && requests.Length == 3,
                "首轮应只对插屏读取一次输入, 每格式一组决策, 共三次实际发单.");

            // 比对完整 ID 和事件顺序, 两个插屏请求应共用同一轮的 US 决策.
            foreach (var decision in decisions)
            {
                var id = decision.Parameters["decision_id"];
                var format = decision.Parameters["ad_format"];
                var snapshot = snapshots.Single(item => id.Equals(item.Parameters["decision_id"]));
                var firstRequest = requests.First(item => format.Equals(item.Parameters["ad_format"]));
                TestAssert.That(events.IndexOf(decision) < events.IndexOf(snapshot) &&
                    events.IndexOf(snapshot) < events.IndexOf(firstRequest) &&
                    requests.Where(item => format.Equals(item.Parameters["ad_format"]))
                        .All(item => id.Equals(item.Parameters["decision_id"])), "首轮决策、快照与实际发单不匹配.");
                if (format.Equals("INTER"))
                    TestAssert.That(decision.Parameters["decision_country"].Equals("US") &&
                        snapshot.Parameters["session_duration"].Equals(1L), "插屏首轮未使用就绪时的输入.");
            }
        }

        /// <summary>Firebase 迟到且曾超时时, 仅交付每个格式首轮的原始参数, 不重放请求和后续轮次.</summary>
        internal static void LateFirebase()
        {
            // 冻结决策时间与宿主值. 远程配置成功会再次通知状态, 用于检查是否重复补发.
            const long selectedAt = 1797906733540L;
            var timestamps = new Queue<long>([selectedAt, selectedAt + 5000]);
            var reads = 0;
            using var fixture = new InitializationFixture(config =>
            {
                config.Revenue = new AdRevenueConfig();
                config.InterstitialIds = ["inter-base", "inter-target"];
                config.Tracking.UtcNow = timestamps.Peek;
                config.Tracking.ConfigVersion = "initial";
                config.ModelContext = () => new AdModelContext { Country = "US", SessionSeconds = ++reads };
                config.Model = _ => Task.FromResult<double?>(5);
                config.Firebase.DependencyTimeout = TimeSpan.FromSeconds(1);
                config.Firebase.RemoteConfig.Defaults = new() { ["group"] = 1 };
            });
            fixture.Start();
            fixture.Frames.Advance(15);
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(fixture.Loader.Requests.Count == 3 && reads == 1 && fixture.Firebase.Events.Count == 0 &&
                !string.IsNullOrEmpty(fixture.Runtime.State.FirebaseError), "等待依赖阻塞首载或未就绪时提前发送.");

            // 后续业务仍在进行, 变更当前时间和配置并模拟下一轮决策, 不得覆盖原来的待发记录.
            timestamps.Dequeue();
            fixture.Config.Tracking.ConfigVersion = "later";
            fixture.Tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER,
                new AdEventData { DecisionId = "later-decision" });
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            var events = fixture.Firebase.Events;
            var decisions = events.Where(item => item.Name == "ls_ad_decision").ToArray();
            var snapshots = events.Where(item => item.Name == "ls_ad_snapshot").ToArray();
            TestAssert.That(fixture.Runtime.State.RemoteConfigApplied && reads == 1 &&
                events.Count == 4 && decisions.Length == 2 && snapshots.Length == 2,
                "迟到就绪应只投递首轮两组, 不得重读输入、补发加载或响应重复状态通知.");

            // 按原始决策键配对, 首轮时钟与会话时长必须取自选档当时.
            foreach (var decision in decisions)
            {
                var id = decision.Parameters["decision_id"];
                var snapshot = snapshots.Single(item => id.Equals(item.Parameters["decision_id"]));
                TestAssert.That(!id.Equals("later-decision") && decision.Parameters["decision_time_ms"].Equals(selectedAt) &&
                    decision.Parameters["config_version"].Equals("initial"), "延迟投递污染了决策版本、时间或关联键.");
                if (decision.Parameters["ad_format"].Equals("INTER"))
                    TestAssert.That(snapshot.Parameters["session_duration"].Equals(1L), "重新读取了插屏模型输入.");
            }
        }

        /// <summary>首次采用和实际投递两端都要求授权, 运行时退出后旧通知失效.</summary>
        internal static void ConsentAndShutdown()
        {
            // 先拒绝后授权时, 首轮禁止暂存, 也不能把授权后的第二次决策冒充首轮.
            // 先授权后拒绝时, 已暂存的原始参数必须在实际投递时再次检查.
            foreach (var initiallyAllowed in new[] { false, true })
            {
                using var fixture = new InitializationFixture(config =>
                {
                    config.Revenue = new AdRevenueConfig();
                    config.Tracking.CanSend = () => initiallyAllowed;
                });
                fixture.Start();
                fixture.Frames.Advance(15);
                fixture.Config.Tracking.CanSend = () => !initiallyAllowed;
                fixture.Tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER,
                    new AdEventData { DecisionId = "second" });
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                TestAssert.That(fixture.Firebase.Events.Count == 0 && fixture.Loader.Requests.Count == 2,
                    "未授权决策被补发或授权变更打断了加载.");

                // 之后重新允许的正式选择应立即成对投递, 无权补发前面的决策.
                fixture.Config.Tracking.CanSend = () => true;
                fixture.Tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER,
                    new AdEventData { DecisionId = "current" });
                TestAssert.That(fixture.Firebase.Events.Count == 2 && fixture.Firebase.Events.All(item =>
                    item.Parameters["decision_id"].Equals("current")), "授权恢复后夹带历史记录或未发新决策.");
            }

            // 已经加载但依赖尚未返回就退出, 随后到达的旧任务不能写入任何点位.
            using var stopped = new InitializationFixture(config => config.Revenue = new AdRevenueConfig());
            stopped.Start();
            stopped.Frames.Advance(15);
            stopped.Runtime.Dispose();
            stopped.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            TestAssert.That(stopped.Firebase.Events.Count == 0, "退出后仍补发旧运行时的启动决策.");
        }

        /// <summary>异步预测和自定义出口不依赖 Firebase, 同步重入不能重复启动预测或抢先发单.</summary>
        internal static void AsyncAndCustomSink()
        {
            // 使用一个插屏梯度, 让预测结果在首次发出 Base 请求后才返回.
            var sink = new RecordingAdEventSink();
            var prediction = new TaskCompletionSource<double?>();
            var calls = 0;
            using var fixture = new InitializationFixture(config =>
            {
                config.RewardedIds = null;
                config.InterstitialIds = ["base", "target"];
                config.Tracking.Sink = sink;
                config.Model = _ =>
                {
                    calls++;
                    return prediction.Task;
                };
            });
            // 模拟宿主在首次读取模型输入期间重入本格式预加载. 未读输入时也要让断言失败.
            var nestedRequest = true;
            var preload = fixture.Runtime.PendingFlow.TryPreloadInterstitial;
            fixture.Config.ModelContext = () =>
            {
                nestedRequest = preload();
                return new AdModelContext { Country = "US" };
            };
            fixture.Start();
            fixture.Frames.Advance(15);
            TestAssert.That(!nestedRequest && calls == 1 && fixture.Loader.Requests.Single().AdUnitId == "base" &&
                !preload(), "同步重入抢先发单、重复推理或阻塞了异步等待时的 Base.");

            // 预测完成后只追加目标, 自定义出口在 Firebase 仍未就绪时立即收到一次正式选择.
            prediction.SetResult(5);
            var decision = sink.Events.Single(item => item.EventType == AdEventType.DecisionSelected);
            var target = sink.Events.Single(item => item.Data.AdUnitId == "target" && item.EventType == AdEventType.LoadRequested);
            TestAssert.That(target.Data.LoadDecisionId == decision.Data.DecisionId && calls == 1 &&
                fixture.Loader.Requests.Count == 2, "异步预测完成后重复选档或目标来源缺失.");
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            TestAssert.That(fixture.Firebase.Events.Count == 0, "自定义出口之外产生了默认 Firebase 旁路.");
        }
    }
}
