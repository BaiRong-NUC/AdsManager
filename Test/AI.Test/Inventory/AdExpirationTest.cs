using System;
using System.Linq;
using System.Runtime.CompilerServices;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Inventory
{
    /// <summary>推进模拟时钟验证库存复核、补货与展示之间的先后顺序.</summary>
    internal static class AdExpirationTest
    {
        private const AdFormat Format = AdFormat.REWARDED; // 默认测试的广告格式.
        private static readonly AdFlowConfig Single = new(new[] { "base" }); // 基准兼任目标的配置.
        private static readonly AdFlowConfig Dual = new(new[] { "base", "target" }); // 可回退至基准的双档配置.
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1); // 用户指定的复核周期.

        /// <summary>从加载成功开始计时, 超过半小时仍以平台结果为准.</summary>
        internal static void PeriodicCheck()
        {
            // 先让加载耗时一分钟, 排除从发单时刻开始计时的实现.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var checks = 0;
            const int validCycles = 35;
            using var flow = new AdFlow(Single, loader, new RecordingAdPresenter(), (_, _) => ++checks <= validCycles, scheduler: clock);
            flow.PreloadOnSdkReady();
            clock.AdvanceBy(TimeSpan.FromMinutes(1));
            flow.OnAdLoaded(Format, "base");

            // 每次只在到达一分钟边界时查询, 连续有效 35 分钟的库存无需重载.
            for (var cycle = 0; cycle < validCycles; cycle++)
            {
                clock.AdvanceBy(Interval - TimeSpan.FromTicks(1));
                TestAssert.That(checks == cycle, "未满一分钟提前复核.");
                clock.AdvanceBy(TimeSpan.FromTicks(1));
                TestAssert.That(checks == cycle + 1 && loader.Requests.Count == 1, "有效库存复核次数或加载次数错误.");
            }

            // 下一次查询才失效, 补货在途期间不复核, 成功后重新计时.
            clock.AdvanceBy(Interval);
            TestAssert.That(loader.Requests.Count == 2, "定时确认失效后未立即补货.");
            clock.AdvanceBy(Interval);
            flow.OnAdLoaded(Format, "base");
            clock.AdvanceBy(Interval);
            TestAssert.That(checks == validCycles + 2 && loader.Requests.Count == 3, "补货后没有按新周期复核.");
        }

        /// <summary>异常保留库存, 确认失效后首次补货失败沿用两秒退避.</summary>
        internal static void QueryAndRetry()
        {
            // 第一次模拟平台查询异常, 第二次明确返回失效.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var checks = 0;
            using var flow = new AdFlow(Single, loader, new RecordingAdPresenter(),
                (_, _) => ++checks == 1 ? throw new InvalidOperationException("模拟查询异常.") : false, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            clock.AdvanceBy(Interval);
            TestAssert.That(!flow.TryPreloadRewarded() && loader.Requests.Count == 1, "查询异常误清库存.");

            // 只有实际加载失败才计入退避, 反复恢复前台不能绕过等待.
            clock.AdvanceBy(Interval);
            TestAssert.That(loader.Requests.Count == 2, "查询异常后没有继续复核.");
            flow.OnAdLoadFailed(Format, "base");
            flow.OnForeground();
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 2, "补货失败后提前重试.");
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
            TestAssert.That(loader.Requests.Count == 3, "失效事件错误增加了退避次数.");
        }

        /// <summary>展示选档发现目标过期, 兜底先关闭时等待补货的真实结果.</summary>
        internal static void FallbackBeforeRefill()
        {
            // 两档曾成功加载, 展示前仅基准仍可用.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(Dual, loader, presenter, (_, id) => id == "base", TestPrices.First, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoaded(Format, "target");
            TestAssert.That(flow.TryShowRewarded("fallback", null) && presenter.Requests.Single().AdUnitId == "base",
                "目标过期后应展示基准.");
            TestAssert.That(loader.Requests.Count == 2, "展示选档过程中同步发起了补货.");

            // 关闭后仍预测同一目标, 旧的补货任务不得重复发单.
            presenter.Requests.Single().OnAdClosed();
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().AdUnitId == "target", "兜底关闭后漏补目标.");
            flow.OnAdLoadFailed(Format, "target");
            clock.AdvanceBy(Interval);
            TestAssert.That(loader.Requests.Count == 5 && loader.Requests.Last().AdUnitId == "target", "当前目标失败后应正常退避重试.");
        }

        /// <summary>展示前两档都失效时只补各自缺口, 手动预加载与排队补货去重.</summary>
        internal static void BothExpired()
        {
            // 两档均被平台判定失效, 本次请求不能展示.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            using var flow = new AdFlow(Dual, loader, new RecordingAdPresenter(), (_, _) => false, TestPrices.First, scheduler: clock);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(Format, "base");
            flow.OnAdLoaded(Format, "target");
            TestAssert.That(!flow.TryShowRewarded("empty", null), "不应交付失效库存.");
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 4 && !flow.TryPreloadRewarded(), "两档未各自补货一次.");

            // 新库存失效后手动抢先补货并成功, 旧任务不能重新检查或清除新库存.
            flow.OnAdLoaded(Format, "base");
            flow.OnForeground();
            TestAssert.That(flow.TryPreloadRewarded(), "手动补货未取得空闲基准.");
            flow.OnAdLoaded(Format, "base");
            clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(loader.Requests.Count == 5 && !flow.TryPreloadRewarded(), "排队任务误清新库存.");
        }

        /// <summary>平台查询返回前原库存已被消耗并补齐时, 旧结果不能清除新库存.</summary>
        internal static void ReplacedDuringQuery()
        {
            // 直接连接备货流程和库存, 允许在平台查询中模拟状态切换.
            using var clock = new ManualScheduler();
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var units = new AdUnitConfig(Format, new[] { "base" });
            var unit = inventory.GetOrCreate(Format, "base");
            var checks = 0;
            // 构造完毕再绑定模拟平台的回调目标, 首次查询中替换库存.
            var binding = new StrongBox<AdPreloadFlow>();
            var preload = new AdPreloadFlow(preloader, units, (format, id) =>
            {
                if (++checks > 1)
                    return true;

                // 同步预加载不能递归查询. 原库存随后被用掉, 新请求在旧查询返回前成功.
                var current = binding.Value ?? throw new InvalidOperationException("不应在构造期间复核.");
                current.TryPreload();
                unit.TryReserve();
                unit.ReleaseAfterShow();
                current.TryPreload();
                preloader.OnAdLoaded(format, id);
                return false;
            }, scheduler: clock);
            binding.Value = preload;

            // 旧查询返回失效时状态已经再次是 Ready, 必须按库存版本区分.
            preload.TryPreload();
            preloader.OnAdLoaded(Format, "base");
            clock.AdvanceBy(Interval);
            TestAssert.That(checks == 1 && loader.Requests.Count == 2 && unit.State == AdUnitInventoryState.Ready,
                "复核发生重入或旧结果错误释放新库存.");
            clock.AdvanceBy(Interval);
            TestAssert.That(checks == 2, "新库存没有独立的复核周期.");
        }

        /// <summary>焦点切换不干扰展示占用, 退出时撤销复核和未执行的补货.</summary>
        internal static void ForegroundAndExit()
        {
            // 启用两种格式并占用激励, 展示期间的焦点变化不应触发其他查询.
            using var clock = new ManualScheduler();
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(new[] { "base" }, new[] { "inter" });
            var checks = 0;
            using (var flow = new AdFlow(config, loader, presenter, (_, _) => ++checks <= 2, scheduler: clock))
            {
                flow.PreloadOnSdkReady();
                flow.OnAdLoaded(Format, "base");
                flow.OnAdLoaded(AdFormat.INTER, "inter");
                TestAssert.That(flow.TryShowRewarded("busy", null), "激励占用失败.");
                flow.OnForeground();
                TestAssert.That(checks == 1, "展示期间焦点变化触发了查询.");
                clock.AdvanceBy(Interval);
                TestAssert.That(checks == 2 && loader.Requests.Count == 2, "定时检查干扰已占用库存.");

                // 关闭后恢复前台, 插屏失效只补一次. 再次失效后立即退出.
                presenter.Requests.Single().OnAdClosed();
                flow.OnForeground();
                flow.OnForeground();
                clock.AdvanceBy(TimeSpan.Zero);
                TestAssert.That(loader.Requests.Count == 4 && loader.Requests.Last().Format == AdFormat.INTER, "前台补货次数错误.");
                flow.OnAdLoaded(AdFormat.INTER, "inter");
                flow.OnForeground();
                flow.OnAdLoaded(Format, "base");
            }

            // 继续推进共享时钟, 两种格式都不应再访问平台.
            clock.AdvanceBy(Interval);
            TestAssert.That(checks == 4 && loader.Requests.Count == 4, "退出后仍有复核或补货任务.");
        }
    }
}
