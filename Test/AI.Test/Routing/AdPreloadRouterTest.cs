using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Routing
{
    internal static class AdPreloadRouterTest
    {
        private const AdFormat Format = AdFormat.REWARDED;
        private const string Target = "rewarded-target";
        private const string Fallback = "rewarded-fallback";

        private static readonly AdUnitRoute Route = new(Format, new[] { Fallback, Target });

        /// <summary>目标成功后即使收到迟到失败, 平台也只收到最初的一次目标请求.</summary>
        internal static void TargetSuccessIgnoresLateFailure()
        {
            // 业务连续触发两次预加载. 通过共享预加载器回传错误格式和未知 ID, 原目标仍应等待结果.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var router = new AdPreloadRouter(preloader, Route);
            TestAssert.That(router.TryPreload(), "首次预加载应发出目标请求.");
            TestAssert.That(!router.TryPreload(), "重复预加载应复用目标请求.");
            preloader.OnAdLoadFailed(AdFormat.INTER, Target);
            preloader.OnAdLoadFailed(Format, "unknown");
            TestAssert.That(inventory.TryGet(Format, Target, out var target) && target.State == AdUnitInventoryState.Loading,
                "无关回调应保留目标的在途状态.");

            // 先成功再失败, 检查迟到的失败没有释放广告, 重复业务调用也没有额外请求.
            preloader.OnAdLoaded(Format, Target);
            preloader.OnAdLoadFailed(Format, Target);
            TestAssert.That(target.State == AdUnitInventoryState.Ready, "迟到失败应保留已就绪的目标.");
            TestAssert.That(!router.TryPreload(), "目标就绪后应复用库存.");
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0] == (Format, Target),
                "目标成功时平台应只收到一次目标请求.");
        }

        /// <summary>目标明确失败后只加载一次兜底. 兜底失败结束本轮, 下一次业务调用才开始新一轮.</summary>
        internal static void TargetFailureRequestsFallbackOnce()
        {
            // 从两档均空闲开始. 模拟目标失败, 检查状态转换和实际平台请求顺序.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var router = new AdPreloadRouter(preloader, Route);
            router.TryPreload();
            preloader.OnAdLoadFailed(Format, Target);
            TestAssert.That(inventory.TryGet(Format, Target, out var target) && target.State == AdUnitInventoryState.Idle,
                "目标失败后应恢复空闲.");
            TestAssert.That(inventory.TryGet(Format, Fallback, out var fallback) && fallback.State == AdUnitInventoryState.Loading,
                "目标失败后兜底应正在加载.");
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[0] == (Format, Target) && loader.Requests[1] == (Format, Fallback),
                "目标失败时应先后收到目标和兜底请求.");

            // 兜底加载中收到重复业务调用和重复目标失败, 再收到兜底自己的失败, 三者都不能发起第三次加载.
            TestAssert.That(!router.TryPreload(), "兜底在途时应复用本轮请求.");
            preloader.OnAdLoadFailed(Format, Target);
            preloader.OnAdLoadFailed(Format, Fallback);
            TestAssert.That(fallback.State == AdUnitInventoryState.Idle, "兜底失败后应恢复空闲.");
            TestAssert.That(loader.Requests.Count == 2, "兜底失败应结束本轮, 平台请求数应停在两次.");

            // 下一次显式调用才重新从目标开始. 第二轮让兜底成功, 验证之后可以复用就绪的兜底.
            TestAssert.That(router.TryPreload() && loader.Requests[2] == (Format, Target), "下一轮应重新请求目标.");
            preloader.OnAdLoadFailed(Format, Target);
            preloader.OnAdLoaded(Format, Fallback);
            TestAssert.That(fallback.State == AdUnitInventoryState.Ready, "兜底成功后应就绪.");
            TestAssert.That(!router.TryPreload() && loader.Requests.Count == 4, "兜底就绪后应复用已有广告.");
        }

        /// <summary>直接加载同一目标的失败不能被后来的路由认领, 即使该目标曾通过路由成功加载.</summary>
        internal static void DirectLoadKeepsItsOwnFailureHandling()
        {
            // 先通过路由成功加载并消耗一条目标广告. 下一次加载使用同一份库存和同一个平台回调入口.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var router = new AdPreloadRouter(preloader, Route);
            router.TryPreload();
            preloader.OnAdLoaded(Format, Target);
            TestAssert.That(inventory.TryGet(Format, Target, out var target) && target.TryReserve(), "应能占用目标广告.");
            target.ReleaseAfterShow();

            // 直接预加载先取得资格, 路由稍后触发. 平台失败只结束直接请求, 不应执行前一轮或后来路由的兜底.
            TestAssert.That(preloader.TryPreload(Format, Target), "直接预加载应取得加载资格.");
            TestAssert.That(!router.TryPreload(), "路由应复用已经发出的目标请求.");
            preloader.OnAdLoadFailed(Format, Target);
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[1] == (Format, Target),
                "直接预加载失败后平台不应收到兜底请求.");
        }

        /// <summary>平台在 Load 返回前连续报告两档失败时, 仍应按顺序各加载一次并释放两档库存.</summary>
        internal static void SynchronousFailuresEndRound()
        {
            // 模拟平台记录每条请求后立即报告失败, 使兜底请求和兜底回调都发生在目标 Load 返回前.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            loader.OnRequest = preloader.OnAdLoadFailed;
            var router = new AdPreloadRouter(preloader, Route);

            // 业务只调用一次. 当调用返回时, 整轮应已结束, 无需补发回调来释放库存.
            TestAssert.That(router.TryPreload(), "平台同步回调时也应记录已发出的目标请求.");
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[0] == (Format, Target) && loader.Requests[1] == (Format, Fallback),
                "同步失败时平台应依次收到目标和兜底请求.");
            TestAssert.That(inventory.TryGet(Format, Target, out var target) && target.State == AdUnitInventoryState.Idle,
                "同步回调结束后目标应空闲.");
            TestAssert.That(inventory.TryGet(Format, Fallback, out var fallback) && fallback.State == AdUnitInventoryState.Idle,
                "同步回调结束后兜底应空闲.");
        }
    }
}
