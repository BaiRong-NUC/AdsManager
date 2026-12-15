using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LSFramework.Ads.Host.Unity;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.AI.Test.Statistics;
using LSFramework.Ads.Contracts;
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
                TestAssert.That(!UnityAdsManager.TryShowRewarded("revive", reward, close) && closes == 1, "未初始化应结束点击.");
                var sink = new RecordingAdEventSink();
                var config = new AdsConfig(
                    rewardedIds: new[] { "test-fallback", "test-target" },
                    interstitialIds: new[] { "inter-base" });
                config.Model = TestPrices.First;
                config.Tracking.LocalFiles = false;
                var store = new MemoryStatisticsStore();
                config.Tracking.LocalStatistics = true;
                config.Tracking.StatisticsStore = store;
                config.Tracking.Sink = sink;
                UnityAdsManager.Configure(config);
                TestAssert.That(UnityAdsManager.Init() && UnityAdsManager.Init(), "重复初始化应复用已启动的宿主.");
                TestAssert.That(context.PendingCount == 3, "宿主首轮应安排两个激励单元及一个插屏单元.");
                TestAssert.That(sink.Events[0].EventType == AdEventType.DecisionSelected
                    && sink.Events[0].Data.Sample?.Environment.IsTest == true, "宿主漏记首轮决策或模拟流量标记.");
                TestAssert.That(!UnityAdsManager.TryPreloadRewarded(), "首轮在途应合并重复预加载.");
                TestAssert.That(!UnityAdsManager.TryShowRewarded("revive", reward, close) && closes == 2, "尚未就绪应立即结束点击.");

                // 按入队顺序投递激励基准、激励最高档和插屏基准档的加载结果, 再展示已就绪的激励.
                context.Advance();
                context.Advance();
                context.Advance();
                TestAssert.That(UnityAdsManager.TryShowRewarded("revive", reward, close) && rewards == 0, "开始展示时应继续等候奖励.");

                // 奖励先到, 关闭前的再次点击仍需立即结束且不能发奖.
                context.Advance();
                TestAssert.That(rewards == 1 && closes == 2, "发奖后仍应等待本次展示关闭.");
                TestAssert.That(!UnityAdsManager.TryShowRewarded("again", reward, close) && closes == 3, "展示中重复点击应独立结束.");

                // 投递关闭和补货, 核对原会话独立结束, 新的展示可以再次交付完整奖励和关闭.
                context.Advance();
                TestAssert.That(closes == 4 && rewards == 1, "原会话应单独收到一次关闭.");
                context.Advance();
                TestAssert.That(UnityAdsManager.TryShowRewarded("revive", reward, close), "补货后应能再次展示.");
                context.Advance();
                context.Advance();
                TestAssert.That(rewards == 2 && closes == 5, "第二次展示也应各交付一次奖励和关闭.");

                // 本地只累计确认展示, 全部请求和奖励仍可从事件接收器观察.
                UnityAdsManager.FlushTracking();
                var stats = UnityAdsManager.Statistics.Read(AdFormat.REWARDED);
                TestAssert.That(stats.SessionDisplayed == 2 && store.Saved?.TodayDisplayed == 2 &&
                    sink.Events.Count(item => item.EventType == AdEventType.ShowRequested) == 4 &&
                    sink.Events.Count(item => item.EventType == AdEventType.RewardReceived) == 2,
                    "宿主应独立保存本地统计并保留被拦截的机会.");
            }
            finally
            {
                // 恢复测试进程原有的调度上下文, 后续用例可继续使用自己的队列.
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        private sealed class GameContext : SynchronizationContext
        {
            private readonly Queue<Action> _pending = new();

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
