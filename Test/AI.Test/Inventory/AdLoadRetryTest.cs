using System;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Inventory
{
    /// <summary>通过公开流程入口模拟加载结果, 用平台收到的真实发单顺序检查退避.</summary>
    internal static class AdLoadRetryTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 重试场景默认使用的广告格式.
        private static readonly AdFlowConfig Single = new(new[] { "base" }); // 基准兼任目标的单档配置.
        private static readonly AdFlowConfig Dual = new(new[] { "base", "target" }); // 基准和目标独立退避的双档配置.

        /// <summary>基准兼任目标时持续退避, 真实成功后重新从两秒起步.</summary>
        internal static void BaseDelayAndReset()
        {
            // 模拟 SDK 长时间未回调, 游戏重复预加载不能将等待超时当作失败.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Single, loader, presenter, (_, _) => true, scheduler: clock);
            flow.PreloadOnSdkReady();
            clock.AdvanceBy(TimeSpan.FromHours(1));
            TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == 1, "在途请求被重复发出.");

            // 每次失败后重复交付旧失败, 并在到期前主动预加载, 均不得改变原定时刻.
            foreach (var seconds in new[] { 2, 4, 8, 16, 32, 64, 64 })
            {
                var before = loader.Requests.Count;
                flow.OnAdLoadFailed(Format, "base", "no fill");
                flow.OnAdLoadFailed(Format, "base", "duplicate");
                clock.AdvanceBy(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
                TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == before, $"提前重试, 间隔应为 {seconds} 秒.");
                clock.AdvanceBy(TimeSpan.FromTicks(1));
                TestAssert.That(loader.Requests.Count == before + 1, $"等待 {seconds} 秒后应仅补一次基准.");
            }

            // 成功后正常展示并关闭, 下一条基准首次失败应恢复两秒间隔.
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(flow.TryShowRewarded("test", null), "重试成功的基准应可展示.");
            presenter.Requests.Single().OnAdClosed();
            var count = loader.Requests.Count;
            flow.OnAdLoadFailed(Format, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == count + 1, "成功后未恢复首次退避时间.");
        }

        /// <summary>同一格式中基准和目标独立退避, 同名的其他格式也不共享次数.</summary>
        internal static void IndependentLimits()
        {
            // 插屏和激励使用相同的基准 ID, 只有激励配置高价目标.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var config = new AdFlowConfig(new[] { "base", "target" }, new[] { "base" });
            using var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoadFailed(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == 5, "基准和目标应各自发出第一次重试.");

            // 两个激励单元等待四秒时, 插屏首次失败只等两秒.
            flow.OnAdLoadFailed(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == 6 && loader.Requests.Last().Format == AdFormat.INTER, "格式间退避串用.");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == 8, "两个激励单元应各自完成第二次重试.");

            // 目标已用尽本轮两次重试, 基准仍能继续补货. 主动预加载不能绕过上限.
            flow.OnAdLoadFailed(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == 9 && loader.Requests.Last() == (Format, "base"),
                "目标用尽额度后只能继续重试基准.");
        }

        /// <summary>目标正在退避时展示基准, 关闭后采用降档分支并取消旧任务.</summary>
        internal static void FallbackChangesTarget()
        {
            // 主动预加载被退避拦截时, 不得提前清除已确认的失败分支.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            TestAssert.That(!flow.TryPreloadRewarded(), "退避期间不应重新发单.");

            // 点击立即使用基准, 关闭后默认模型降到基准. 推进到旧任务之后仍只能看到基准补货.
            TestAssert.That(flow.TryShowRewarded("fallback", null), "目标退避不能阻塞基准展示.");
            presenter.Requests.Single().OnAdClosed();
            clock.AdvanceBy(TimeSpan.FromSeconds(10));
            TestAssert.That(loader.Requests.Select(request => request.AdUnitId).SequenceEqual(new[] { "base", "target", "base" }),
                "降档后旧目标仍在重试.");
        }

        /// <summary>只有实际发出的目标重试可替换失败分支, 基准的等待不随换轮重置.</summary>
        internal static void SuccessfulRetryChangesBranch()
        {
            // 目标先失败, 一秒后基准才失败. 两秒处只有目标能重试并成功.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoadFailed(Format, "target");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            flow.OnAdLoadFailed(Format, "base");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            flow.OnAdLoaded(Format, "target");

            // 关闭后成功分支继续选择目标, 基准必须等到自己的第三秒才补货.
            TestAssert.That(flow.TryShowRewarded("target", null), "基准退避时应能展示目标.");
            presenter.Requests.Single().OnAdClosed();
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().AdUnitId == "target", "未采用重试成功分支.");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 5 && loader.Requests.Last().AdUnitId == "base", "基准退避被换轮重置.");
        }

        /// <summary>相同目标再次入选时允许新的额度, 同步失败不得递归发单.</summary>
        internal static void SameTargetNewRound()
        {
            // 每次目标请求都在 Load 返回前失败, 通过手动推进时间观察完整一轮.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, new FixedModel(), scheduler: clock);
            FailTargetSynchronously(loader, flow);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            TestAssert.That(loader.Requests.Count == 2, "同步失败触发了递归加载.");
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(loader.Requests.Count == 4, "同步失败应只重试两次.");

            // 用掉基准后进入下一轮, 相同目标重新获得首次请求和两次重试.
            TestAssert.That(flow.TryShowRewarded("fallback", null), "额度用尽后应允许基准展示.");
            presenter.Requests.Single().OnAdClosed();
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(loader.Requests.Count(request => request.AdUnitId == "target") == 6, "新一轮目标重试额度错误.");
        }

        /// <summary>配置同步失败平台, 基准结果仍由测试主动交付.</summary>
        /// <param name="loader">本次测试的记录平台.</param>
        /// <param name="flow">接收加载结果的流程.</param>
        private static void FailTargetSynchronously(RecordingAdLoader loader, AdFlow flow)
        {
            loader.OnRequest = (format, id) =>
            {
                if (id == "target")
                    flow.OnAdLoadFailed(format, id);
            };
        }

        /// <summary>目标在下一轮仍被选中时, 不能跳过已有等待或重新计时.</summary>
        internal static void SameTargetKeepsDeadline()
        {
            // 首轮目标失败一秒后消费基准, 模型再次选择同一个目标.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, _) => true, new FixedModel(), scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoadFailed(Format, "target");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(flow.TryShowRewarded("fallback", null), "退避时基准应可展示.");
            presenter.Requests.Single().OnAdClosed();

            // 换轮只能补基准, 再过一秒恰好命中原目标的首次退避截止时间.
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests.Last().AdUnitId == "base", "换轮绕过了目标退避.");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().AdUnitId == "target", "换轮改变了原截止时间.");
        }

        /// <summary>平台无法发单时安排退避, 明确配置错误后停止该单元.</summary>
        internal static void ExceptionAndInvalidUnit()
        {
            // 发单异常经完成通知和异常捕获两个路径返回, 只能创建一次退避.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader { LoadFailure = new InvalidOperationException("模拟发单中断.") };
            using var flow = new AdFlow(Single, loader, new RecordingAdPresenter(), (_, _) => true, scheduler: clock);
            flow.PreloadOnSdkReady();
            loader.LoadFailure = null;
            TestAssert.That(!flow.TryPreloadRewarded(), "发单异常后未退避.");
            clock.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(loader.Requests.Count == 1, "发单异常恢复后应只重试一次.");

            // 平台确认 ID 无效时, 计时器和主动预加载都应停止发单.
            flow.OnAdLoadFailed(Format, "base", "invalid unit", canRetry: false);
            clock.AdvanceBy(TimeSpan.FromMinutes(5));
            TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == 1, "配置错误仍发出请求.");
        }

        /// <summary>流程退出取消自己的等待, 不影响共享时钟的其他任务.</summary>
        internal static void ExitCancelsBoth()
        {
            // 两个单元同时进入退避, 在到期前退出流程.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            using (var flow = new AdFlow(Dual, loader, new RecordingAdPresenter(), (_, _) => true, scheduler: clock))
            {
                flow.PreloadOnSdkReady();
                flow.OnAdLoadFailed(Format, "base");
                flow.OnAdLoadFailed(Format, "target");
            }

            // 共享时钟仍可工作, 已退出流程不再产生平台请求.
            var called = false;
            clock.Schedule(TimeSpan.Zero, () => called = true);
            clock.AdvanceBy(TimeSpan.FromSeconds(5));
            TestAssert.That(called && loader.Requests.Count == 2, "退出未隔离当前流程的重试任务.");
        }

        /// <summary>模拟每次决策均选择中档的模型.</summary>
        private sealed class FixedModel : AdTierModel
        {
            /// <summary>固定目标, 避免默认模型失败降档影响跨轮验证.</summary>
            /// <param name="input">该轮决策快照.</param>
            /// <returns>已完成的中档预测.</returns>
            public override Task<AdTier> PredictAsync(AdTierModelInput input)
            {
                return Task.FromResult(AdTier.Middle);
            }
        }
    }
}
