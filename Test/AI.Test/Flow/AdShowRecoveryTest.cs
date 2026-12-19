using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>通过原展示会话和模拟时钟验证失败后的库存恢复.</summary>
    internal static class AdShowRecoveryTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 主要验证的激励广告格式.
        private static readonly AdFlowConfig Dual = new(new[] { "base", "target" }); // 目标与兜底同时可用的配置.

        /// <summary>目标失败后只结束一次, 保留基准供下一次独立点击使用.</summary>
        internal static void TargetFailureOnce()
        {
            // 准备两档库存, 首次点击应占用目标.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var calls = 0;
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true,
                _ => Task.FromResult<double?>(++calls == 1 ? 1 : null), scheduler: clock);
            StartDual(flow);
            var results = new List<AdShowResult>();
            TestAssert.That(flow.TryShowRewarded("first", results.Add), "目标未提交展示.");
            var first = presenter.Requests.Single();

            // 展示失败后连续到达失败、关闭和迟到奖励, 本次不能再展示兜底.
            first.OnAdDisplayFailed(-1, "模拟展示失败.");
            first.OnAdDisplayFailed();
            first.OnAdClosed();
            first.OnRewardReceived();
            TestAssert.That(results.Single() == AdShowResult.Failed && presenter.Requests.Count == 1, "失败后重复通知、发奖或展示.");
            TestAssert.That(loader.Requests.Count == 2, "失败回调中同步加载了广告.");

            // 下一次点击才能使用基准, 旧会话的补货不能占用全屏展示权.
            TestAssert.That(flow.TryShowRewarded("second", null) && presenter.Requests.Last().AdUnitId == "base",
                "目标失败后没有保留可用的基准.");
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests.Last() == (Format, "target"), "没有单独补货目标.");

            // 补货失败后再关闭基准, 新一轮无预测值时应取消旧目标的重试.
            flow.OnAdLoadFailed(Format, "target");
            presenter.Requests.Last().OnAdClosed();
            first.OnAdDisplayFailed();
            clock.AdvanceBy(TimeSpan.FromSeconds(5));
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().AdUnitId == "base", "换档后旧目标仍在补货.");
        }

        /// <summary>插屏兜底失败时只恢复基准, 保留目标退避并允许激励立即展示.</summary>
        internal static void FallbackAndOtherFormat()
        {
            // 插屏目标处于首次退避, 激励和插屏基准都已就绪.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(["reward"], ["base", "target"]) { LowerOnLoadFailure = false };
            using var flow = new AdFlow(config, loader, presenter, (_, _) => true, TestPrices.First, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "reward");
            flow.OnAdLoaded(AdFormat.INTER, "base");
            flow.OnAdLoadFailed(AdFormat.INTER, "target");

            // 先让插屏失败, 再开始激励, 验证旧关闭不会打断新会话.
            TestAssert.That(flow.TryShowInterstitial("inter"), "插屏兜底未展示.");
            var inter = presenter.Requests.Single();
            inter.OnAdDisplayFailed();
            TestAssert.That(flow.TryShowRewarded("reward", null), "插屏失败未释放全屏权.");
            inter.OnAdClosed();
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last() == (AdFormat.INTER, "base"), "兜底失败补错单元.");

            // 原目标仍应在原定时刻重试, 不能因兜底失败提前换轮.
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == 5 && loader.Requests.Last() == (AdFormat.INTER, "target"), "目标退避被更改.");
        }

        /// <summary>平台抛错后异步补货, 实际加载失败才开始退避, 成功后恢复定时复核.</summary>
        internal static void ExceptionRetryAndReview()
        {
            // 单档展示调用直接抛错, 游戏仍应收到一次结束通知.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter { OnShow = _ => throw new InvalidOperationException("模拟展示异常.") };
            var config = new AdFlowConfig(new[] { "base" });
            var checks = 0;
            var results = new List<AdShowResult>();
            using var flow = new AdFlow(config, loader, presenter, (_, _) => ++checks == 1, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(!flow.TryShowRewarded("throw", results.Add) && results.Single() == AdShowResult.Failed,
                "调用异常未交付一次失败结果.");

            // 首次补货不等待, 只有该次加载失败才开始两秒退避.
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 2, "调用异常没有安排补货.");
            flow.OnAdLoadFailed(Format, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 2, "失败后提前重试.");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 3, "首次退避未保持两秒.");

            // 重试成功的库存满一分钟时模拟过期, 应再次补货.
            flow.OnAdLoaded(Format, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(59));
            TestAssert.That(checks == 1, "新库存提前复核.");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(checks == 2 && loader.Requests.Count == 4, "恢复后未按一分钟复核并补货.");
        }

        /// <summary>手动补货先完成后, 同单元旧事件和旧任务都不能结束新展示.</summary>
        internal static void ManualRefillAndExit()
        {
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using (var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, TestPrices.First, scheduler: clock))
            {
                // 先确认奖励再失败, 迟到奖励不能重复交付. 手动预加载抢在排队任务前执行.
                StartDual(flow);
                var results = new List<AdShowResult>();
                TestAssert.That(flow.TryShowRewarded("same", results.Add), "首次展示未发出.");
                var first = presenter.Requests.Single();
                first.OnRewardReceived();
                first.OnAdDisplayFailed();
                first.OnRewardReceived();
                TestAssert.That(results.Single() == AdShowResult.Rewarded && flow.TryPreloadRewarded(), "奖励重复或手动补货未发出.");
                clock.AdvanceBy(TimeSpan.Zero);
                TestAssert.That(loader.Requests.Count == 3, "排队任务重复发单.");

                // 同一版位再次占用目标后投递原会话事件, 新会话应继续持有全屏权.
                flow.OnAdLoaded(Format, "target");
                TestAssert.That(flow.TryShowRewarded("same", null) && presenter.Requests.Last().AdUnitId == "target", "目标未恢复.");
                first.OnAdClosed();
                first.OnAdDisplayFailed();
                TestAssert.That(!flow.TryShowRewarded("busy", null), "旧事件释放了新展示.");
                presenter.Requests.Last().OnAdDisplayFailed();
            }

            // 第二次失败后立即退出, 继续推进调度器不能触发补货.
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(loader.Requests.Count == 3, "退出后仍执行失败恢复.");
        }

        /// <summary>正常关闭和调用异常同时发生时, 先到的正常关闭决定下一轮.</summary>
        internal static void ClosedBeforeThrow()
        {
            // 模拟平台先关闭, 随后在同一个 Show 调用中抛错.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, TestPrices.First, scheduler: clock);
            StartDual(flow);
            var closes = 0;
            presenter.OnShow = session =>
            {
                session.OnAdClosed();
                throw new InvalidOperationException("模拟关闭后抛错.");
            };

            // 正常关闭已发出新请求, 模拟其失败后再交付迟到事件, 不能绕过退避.
            TestAssert.That(!flow.TryShowRewarded("closed", _ => closes++), "抛错后不应返回提交成功.");
            TestAssert.That(loader.Requests.Count == 3, "正常关闭未立即换轮.");
            flow.OnAdLoadFailed(Format, "target");
            presenter.Requests.Single().OnAdDisplayFailed();
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(closes == 1 && loader.Requests.Count == 3, "迟到异常重复关闭或补货.");
        }

        /// <summary>启动双档激励并模拟两档都成功加载.</summary>
        /// <param name="flow">使用双档配置的广告流程.</param>
        private static void StartDual(AdFlow flow)
        {
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoaded(Format, "target");
        }
    }
}
