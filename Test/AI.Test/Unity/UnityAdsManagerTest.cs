using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.AI.Test.Statistics;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    internal static class UnityAdsManagerTest
    {
        /// <summary>从启动到关闭逐步投递模拟事件, 验证每次点击归属的游戏回调.</summary>
        internal static void ReviveOnMainThread()
        {
            // 用可单步推进的主线程队列运行宿主, 使加载、奖励和关闭分别处于可观察的状态.
            var original = SynchronizationContext.Current;
            var context = new GameContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                // 未初始化和加载中的点击各自立即结束. 重复初始化和预加载不能多排一次加载.
                var closes = 0;
                var rewards = 0;
                Action close = () => closes++;
                Action reward = () => rewards++;
                TestAssert.That(!AdsManager.TryShowRewarded("revive", reward, close) && closes == 1, "未初始化应结束点击.");
                var sink = new RecordingAdEventSink();
                // 阻塞训练接收器的第一条写入, 验证普通接收器和游戏流程仍能继续推进.
                var mainThread = Environment.CurrentManagedThreadId;
                var delivered = new ConcurrentQueue<AdEvent>();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var authorized = new StrongBox<bool>(true);
                var training = new RecordingAdEventSink();
                training.OnTrack = item =>
                {
                    delivered.Enqueue(item);
                    if (item.Sequence != 1)
                        return;

                    // 首条失败后仍需交付新授权的后续事件, 原队列内被撤销授权的记录必须丢弃.
                    if (Environment.CurrentManagedThreadId != mainThread)
                        entered.SetResult();
                    release.Task.Wait(TimeSpan.FromSeconds(5));
                    throw new InvalidOperationException("模拟训练接收器写入失败.");
                };
                var config = new AdsConfig(
                    rewardedIds: new[] { "test-fallback", "test-target" },
                    interstitialIds: new[] { "inter-base" });
                config.Model = TestPrices.First;
                config.ModelContext = () => new AdModelContext { ActiveDays7D = 4 };
                config.Tracking.ModelVersion = "test-model";
                config.Tracking.LocalFiles = false;
                var store = new MemoryStatisticsStore();
                TestAssert.That(config.Tracking.LocalStatistics && config.LowerOnLoadFailure, "统一入口应默认启用历史和退档.");
                config.Tracking.StatisticsStore = store;
                config.Tracking.Sink = sink;
                config.Tracking.TrainingSink = training;
                config.Tracking.CanSend = () => Volatile.Read(ref authorized.Value);
                TestAssert.That(AdsManager.Init(config) && AdsManager.Init(config), "重复初始化应复用已启动的宿主.");
                TestAssert.That(entered.Task.Wait(TimeSpan.FromSeconds(3)), "训练明细未独立在后台交付.");
                AdsManager.UpdateGameContext(new AdShowContext { UnitId = "first" });
                TestAssert.That(context.PendingCount == 3, "宿主首轮应安排两个激励单元及一个插屏单元.");
                TestAssert.That(sink.Events[0].EventType == AdEventType.DecisionSelected
                    && sink.Events[0].Data.Adopted?.IsTest == true
                    && sink.Events[0].Data.PredictionInput?.Context?.ActiveDays7D == 4
                    && sink.Events[0].Data.PredictionInput?.ModelVersion == "test-model", "宿主漏记首轮输入、版本或模拟流量标记.");
                TestAssert.That(!AdsManager.TryPreloadRewarded(), "首轮在途应合并重复预加载.");
                // 在首条仍写入时撤销授权并点击, 恢复后只允许新产生的回调进入训练接收器.
                Volatile.Write(ref authorized.Value, false);
                TestAssert.That(!AdsManager.TryShowRewarded("revive", reward, close) && closes == 2, "尚未就绪应立即结束点击.");
                var deniedThrough = sink.Events.Last().Sequence;
                Volatile.Write(ref authorized.Value, true);
                release.SetResult();

                // 按入队顺序投递激励基准、激励最高档和插屏基准档的加载结果, 再展示已就绪的激励.
                context.Advance();
                context.Advance();
                context.Advance();
                TestAssert.That(AdsManager.TryShowRewarded("revive", reward, close, rewardType: "revive") && rewards == 0,
                    "开始展示时应继续等候奖励.");

                // 奖励先到, 关闭前的再次点击仍需立即结束且不能发奖.
                context.Advance();
                TestAssert.That(rewards == 1 && closes == 2, "发奖后仍应等待本次展示关闭.");
                TestAssert.That(!AdsManager.TryShowRewarded("again", reward, close) && closes == 3, "展示中重复点击应独立结束.");

                // 投递关闭和补货, 核对原会话独立结束, 新的展示可以再次交付完整奖励和关闭.
                context.Advance();
                TestAssert.That(closes == 4 && rewards == 1, "原会话应单独收到一次关闭.");
                context.Advance();
                TestAssert.That(AdsManager.TryShowRewarded("revive", reward, close,
                    new AdShowContext { UnitId = "override" }), "补货后应能再次展示.");
                context.Advance();
                context.Advance();
                TestAssert.That(rewards == 2 && closes == 5, "第二次展示也应各交付一次奖励和关闭.");

                // 单次覆盖只作用于当前展示, 历史事件使用请求时的快照.
                AdsManager.UpdateGameContext(null);
                var submitted = sink.Events.Where(item => item.EventType == AdEventType.ShowSubmitted)
                    .Select(item => item.Data.ShowContext).ToArray();
                TestAssert.That(submitted.Length == 2 && submitted[0]?.UnitId == "first" && submitted[0]?.RewardType == "revive"
                    && submitted[1]?.UnitId == "override" && submitted[1]?.RewardType == null,
                    "单次奖励类型应保留对局信息, 不得污染下一次展示.");

                // 本地只累计确认展示, 全部请求和奖励仍可从事件接收器观察.
                AdsManager.FlushTracking();
                var stats = AdsManager.Statistics.Read(AdFormat.REWARDED);
                TestAssert.That(stats.SessionDisplayed == 2 && store.Saved?.TodayDisplayed == 2 &&
                    sink.Events.Count(item => item.EventType == AdEventType.ShowRequested) == 4 &&
                    sink.Events.Count(item => item.EventType == AdEventType.RewardReceived) == 2,
                    "宿主应独立保存本地统计并保留被拦截的机会.");

                // 核对后台恢复后事件顺序、共享 ID、重复初始化和授权边界. 失败的第一条没有自动重试.
                var expected = sink.Events.Where(item => item.Sequence == 1 || item.Sequence > deniedThrough).ToArray();
                TestAssert.That(SpinWait.SpinUntil(() => delivered.Count >= expected.Length, 3000)
                    && delivered.SequenceEqual(expected) && expected[0].Data.PredictionInput.ModelInput.ActiveDays7D == 4,
                    "授权撤销后补发了积压明细、重复绑定或训练失败阻断后续事件.");
            }
            finally
            {
                // 恢复测试进程原有的调度上下文, 后续用例可继续使用自己的队列.
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        private sealed class GameContext : SynchronizationContext
        {
            private readonly Queue<Action> _pending = new(); // 等待主线程推进的回调.

            /// <summary>等待主线程处理的模拟平台事件数.</summary>
            internal int PendingCount => this._pending.Count;

            /// <summary>记录一次异步投递, 等待测试推进主线程.</summary>
            /// <param name="d">要执行的回调.</param>
            /// <param name="state">传给回调的状态.</param>
            public override void Post(SendOrPostCallback d, object state)
            {
                this._pending.Enqueue(() => d(state));
            }

            /// <summary>执行队首事件, 保留此次执行期间新增的后续事件.</summary>
            internal void Advance()
            {
                this._pending.Dequeue().Invoke();
            }
        }
    }
}
