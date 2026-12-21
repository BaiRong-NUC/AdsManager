using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>复用广告单元和业务版位时, 用真实适配器检查各次展示的奖励、收入以及结束回调.</summary>
    internal static class MaxSessionIsolationTest
    {
        /// <summary>分别覆盖加载给出素材、展示时才给出素材以及仅渠道不同的两条激励.</summary>
        internal static void RepeatedPlacement()
        {
            foreach (var identityAtLoad in new[] { true, false })
            {
                // A 先结算再关闭. B 沿用同一版位, A 的重复奖励和收入先于 B 的展示确认到达.
                ReplayRewarded(identityAtLoad, "old", "new", "Test", "Test", false);
                ReplayRewarded(identityAtLoad, null, null, "OldNetwork", "NewNetwork", false);

                // 同一帧内既有旧回调也有真正属于 B 的提前奖励和收入, 新奖励仍需准确交付.
                ReplayRewarded(identityAtLoad, "old", "new", "OldNetwork", "NewNetwork", true);
            }
        }

        /// <summary>构造两条同单元同版位的广告并控制新旧回调顺序.</summary>
        /// <param name="identityAtLoad">加载回调中是否已出现素材及渠道.</param>
        /// <param name="oldCreative">第一条素材标识, 可缺失.</param>
        /// <param name="currentCreative">第二条素材标识, 可缺失.</param>
        /// <param name="oldNetwork">第一条渠道.</param>
        /// <param name="currentNetwork">第二条渠道.</param>
        /// <param name="early">第二条自身的奖励和收益是否也在确认之前到达.</param>
        private static void ReplayRewarded(bool identityAtLoad, string oldCreative, string currentCreative,
            string oldNetwork, string currentNetwork, bool early)
        {
            // 单元、版位完全相同, 只有素材和渠道可以消除歧义. 所有事件只写入本地接收器.
            const string unit = "rv";
            var sink = new RecordingAdEventSink();
            using var clock = new ManualScheduler();
            clock.AdvanceBy(TimeSpan.FromMilliseconds(100));
            var tracker = new AdTracker(clock.ReadMilliseconds, sink);
            using var platform = new MaxFullScreenPlatform(() => Task.CompletedTask, clock.ReadMilliseconds);
            using var flow = new AdFlow(new AdFlowConfig(rewardedIds: [unit]), platform, platform,
                platform.IsReady, tracker: tracker);
            platform.Bind(flow);
            flow.PreloadOnSdkReady();
            var callbacks = MaxSdkCallbacks.Rewarded;
            var first = Info(unit, oldCreative, oldNetwork, 0.012);
            var second = Info(unit, currentCreative, currentNetwork, 0.003);
            var results = new List<AdShowResult>();

            // A 已经完成入账和发奖, 后续迟到回调不得再次产生业务结果.
            callbacks.OnAdLoadedEvent(unit, first);
            TestAssert.That(flow.TryShowRewarded("entry", results.Add), "第一条激励未提交.");
            callbacks.OnAdDisplayedEvent(unit, first);
            callbacks.OnAdRevenuePaidEvent(unit, first);
            callbacks.OnAdReceivedRewardEvent(unit, default, first);
            callbacks.OnAdHiddenEvent(unit, first);

            // B 尚未确认展示. 旧回调应被排除, 真正属于 B 的提前回调应等待展示确认.
            callbacks.OnAdLoadedEvent(unit, identityAtLoad ? second : new MaxSdkBase.AdInfo());
            TestAssert.That(flow.TryShowRewarded("entry", results.Add), "第二条激励未提交.");
            clock.AdvanceBy(TimeSpan.FromMilliseconds(100));
            callbacks.OnAdReceivedRewardEvent(unit, default, first);
            callbacks.OnAdRevenuePaidEvent(unit, first);
            if (early)
            {
                callbacks.OnAdReceivedRewardEvent(unit, default, second);
                callbacks.OnAdRevenuePaidEvent(unit, second);
            }
            TestAssert.That(sink.Events.Count(e => e.EventType == AdEventType.RewardReceived) == 1,
                "第二条展示确认前已记录无法归属的奖励.");

            // 依次重放 A 的点击、失败、隐藏. 三种回调都不能修改已确认的 B.
            clock.AdvanceBy(TimeSpan.FromMilliseconds(100));
            callbacks.OnAdDisplayedEvent(unit, second);
            callbacks.OnAdClickedEvent(unit, first);
            callbacks.OnAdDisplayFailedEvent(unit, new MaxSdkBase.ErrorInfo(), first);
            callbacks.OnAdHiddenEvent(unit, first);
            TestAssert.That(results.Count == 1 && sink.Events.All(e => e.EventType != AdEventType.ShowClicked),
                "旧点击、失败或隐藏回调影响了当前激励.");

            // 正常结算 B. 重复收入不能覆盖原值, 没有 B 奖励时只能给出 Dismissed.
            callbacks.OnAdRevenuePaidEvent(unit, second);
            callbacks.OnAdHiddenEvent(unit, second);
            var paid = sink.Events.Where(e => e.EventType == AdEventType.RevenuePaid).ToArray();
            TestAssert.That(results.SequenceEqual([AdShowResult.Rewarded, early ? AdShowResult.Rewarded : AdShowResult.Dismissed]) &&
                paid.Length == 2 && paid[0].Data.LoadId != paid[1].Data.LoadId &&
                paid[1].Data.Network == currentNetwork && paid[1].Data.RevenueUsd.Equals(0.003),
                "旧奖励或收入串入新激励, 或本次提前收入未正确确认.");

            // 提前回调和展示确认相隔 100 毫秒. 收入事件要保留收到回调的时间, 与统计使用同一时钟.
            TestAssert.That(paid[1].TimestampUtc == (early ? 200L : 300L),
                "提前收入未沿用采集时钟或错误地记录了确认时间.");
        }

        /// <summary>上一条插屏在另一条同版位插屏确认后才结算, 不能误关当前插屏.</summary>
        internal static void LateInterstitial()
        {
            // 两个会话共用单元和版位, 第一条先关闭且保留未结算关联.
            const string unit = "inter";
            var sink = new RecordingAdEventSink();
            using var platform = new MaxFullScreenPlatform(() => Task.CompletedTask);
            using var flow = new AdFlow(new AdFlowConfig(interstitialIds: [unit]), platform, platform,
                platform.IsReady, tracker: new AdTracker(sink));
            platform.Bind(flow);
            flow.PreloadOnSdkReady();
            var callbacks = MaxSdkCallbacks.Interstitial;
            var first = Info(unit, "first", "Test", 0.02);
            var second = Info(unit, "second", "Test", 0);
            var closed = 0;
            callbacks.OnAdLoadedEvent(unit, first);
            TestAssert.That(flow.TryShowInterstitial("entry", () => closed++), "第一条插屏未提交.");
            callbacks.OnAdDisplayedEvent(unit, first);
            callbacks.OnAdHiddenEvent(unit, first);

            // 第二条加载成功后插入旧确认、旧关闭、旧失败和迟到收入. 原收入必须归回先前展示.
            callbacks.OnAdLoadedEvent(unit, second);
            TestAssert.That(flow.TryShowInterstitial("entry", () => closed++), "第二条插屏未提交.");
            callbacks.OnAdDisplayedEvent(unit, first);
            callbacks.OnAdDisplayedEvent(unit, second);
            callbacks.OnAdHiddenEvent(unit, first);
            callbacks.OnAdDisplayFailedEvent(unit, new MaxSdkBase.ErrorInfo(), first);
            callbacks.OnAdRevenuePaidEvent(unit, first);
            TestAssert.That(closed == 1, "旧终态回调提前结束了当前插屏.");

            // 第二条的真实零价必须独立结算, 两笔收入各自使用原来的展示标识.
            callbacks.OnAdRevenuePaidEvent(unit, second);
            callbacks.OnAdHiddenEvent(unit, second);
            var shown = sink.Events.Where(e => e.EventType == AdEventType.ShowSucceeded).ToArray();
            var paid = sink.Events.Where(e => e.EventType == AdEventType.RevenuePaid).ToArray();
            TestAssert.That(closed == 2 && shown.Length == 2 && paid.Length == 2 &&
                paid[0].Data.ShowId == shown[0].Data.ShowId && paid[1].Data.ShowId == shown[1].Data.ShowId &&
                paid[1].Data.RevenueUsd.Equals(0d), "两条插屏的原收入、零价或展示标识归属错误.");
        }

        /// <summary>创建模拟回调, 只设置本次归属所需的信息.</summary>
        /// <param name="unit">单元标识.</param>
        /// <param name="creative">素材标识.</param>
        /// <param name="network">广告渠道.</param>
        /// <param name="revenue">实际单次美元收入.</param>
        /// <returns>用于同一场展示的 MAX 模拟数据.</returns>
        private static MaxSdkBase.AdInfo Info(string unit, string creative, string network, double revenue)
        {
            return new MaxSdkBase.AdInfo
            {
                AdUnitIdentifier = unit,
                Placement = "entry",
                CreativeIdentifier = creative,
                NetworkName = network,
                Revenue = revenue
            };
        }
    }
}
