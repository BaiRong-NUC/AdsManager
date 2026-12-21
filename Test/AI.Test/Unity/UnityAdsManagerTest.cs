using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LSFramework.Ads.Contracts;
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
                var results = new List<AdShowResult>();
                TestAssert.That(!AdsManager.TryShowRewarded("revive", results.Add) && results.Single() == AdShowResult.Failed,
                    "未初始化应立即返回一次失败结果.");
                var sink = new RecordingAdEventSink();
                // 用本地接收器替换广告出口, 仍由统一入口绑定模型及两种格式的统计.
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
                TestAssert.That(AdsManager.Init(config) && AdsManager.Init(config), "重复初始化应复用已启动的宿主.");
                AdsManager.UpdateGameContext(new AdShowContext { UnitId = "first" });
                TestAssert.That(context.PendingCount == 3, "宿主首轮应安排两个激励单元及一个插屏单元.");
                TestAssert.That(sink.Events[0].EventType == AdEventType.DecisionSelected
                    && sink.Events[0].Data.Adopted?.IsTest == true
                    && sink.Events[0].Data.PredictionInput?.Context?.ActiveDays7D == 4
                    && sink.Events[0].Data.PredictionInput?.ModelVersion == "test-model", "宿主漏记首轮输入、版本或模拟流量标记.");
                TestAssert.That(!AdsManager.TryPreloadRewarded(), "首轮在途应合并重复预加载.");
                // 模拟平台尚未返回, 此次点击应结束且不消耗后续加载的库存.
                TestAssert.That(!AdsManager.TryShowRewarded("revive", results.Add) && results.Count == 2 && results.Last() == AdShowResult.Failed,
                    "尚未就绪应立即结束点击.");

                // 按入队顺序投递激励基准、激励最高档和插屏基准档的加载结果, 再展示已就绪的激励.
                context.Advance();
                context.Advance();
                context.Advance();
                TestAssert.That(AdsManager.TryShowRewarded("revive", results.Add, rewardType: "revive") && results.Count == 2,
                    "开始展示时应继续等候奖励.");

                // 奖励先到, 关闭前的再次点击仍需立即结束且不能发奖.
                context.Advance();
                TestAssert.That(results.Count == 2, "奖励确认后仍应等待本次展示关闭.");
                TestAssert.That(!AdsManager.TryShowRewarded("again", results.Add) && results.Count == 3 && results.Last() == AdShowResult.Failed,
                    "展示中重复点击应独立结束.");

                // 关闭后才交付原会话奖励. 补货完成后再次展示, 每次请求都应收到唯一结果.
                context.Advance();
                TestAssert.That(results.Count == 4 && results.Last() == AdShowResult.Rewarded, "原会话应在关闭时交付奖励.");
                context.Advance();
                TestAssert.That(AdsManager.TryShowRewarded("revive", results.Add,
                    new AdShowContext { UnitId = "override" }), "补货后应能再次展示.");
                context.Advance();
                context.Advance();
                TestAssert.That(results.Count == 5 && results.Last() == AdShowResult.Rewarded, "第二次展示应独立交付一次奖励.");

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

                // 两次初始化仍共享一条事件序列, 详细接收器能取得真实输入.
                TestAssert.That(sink.Events.Select(item => item.EventId).Distinct().Count() == sink.Events.Count
                    && sink.Events[0].Data.PredictionInput?.ModelInput?.ActiveDays7D == 4, "重复绑定或遗漏首轮输入.");
            }
            finally
            {
                // 恢复测试进程原有的调度上下文, 后续用例可继续使用自己的队列.
                AdsManager.StopSimulation();
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }
    }
}
