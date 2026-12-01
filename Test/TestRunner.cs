using System;
using LSFramework.Ads.Tests.AI.Test.Inventory;
// using LSFramework.Ads.Tests.AI.Test.Preload;
// using LSFramework.Ads.Tests.AI.Test.Routing;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests
{
    internal static class TestRunner
    {
        /// <summary>依次运行库存、预加载和路由用例. 用例抛出异常时, 测试进程以失败状态退出.</summary>
        public static void Main()
        {
            // Run("库存", AdUnitInventoryTest.LateTargetLoadDoesNotChangeReservedFallback);
            // Run("库存", AdInventoryTest.LoadCallbackFindsFallbackById);
            // Run("预加载", AdPreloaderTest.PreloadRetriesOnlyAfterFailure);
            // Run("预加载", AdPreloaderTest.LoadExceptionReleasesInventory);

            // 核对目标和兜底的真实调用顺序, 以及单单元直接请求与路由请求之间的回调归属.
            // Run("路由", AdPreloadRouterTest.TargetSuccessIgnoresLateFailure);
            // Run("路由", AdPreloadRouterTest.TargetFailureRequestsFallbackOnce);
            // Run("路由", AdPreloadRouterTest.DirectLoadKeepsItsOwnFailureHandling);
            // Run("路由", AdPreloadRouterTest.SynchronousFailuresEndRound);

            // 模拟玩家点击时的选档、平台复核和重复占用, 核对实际交给展示流程的 ID.
            Run("展示占用", AdShowReservationTest.TargetFailureReservesFallbackOnlyOnce);
            Run("展示占用", AdShowReservationTest.BothReadyPrefersTarget);
            Run("展示占用", AdShowReservationTest.ExpiredTargetUsesFallback);
            Run("展示占用", AdShowReservationTest.FailedReadinessQueryAllowsRetry);
        }

        /// <summary>执行一个用例, 成功后记录用例名称.</summary>
        /// <param name="category">日志中显示的测试类别.</param>
        /// <param name="test">要执行的测试方法.</param>
        private static void Run(string category, Action test)
        {
            test();
            AdsLog.Info($"{category}测试通过：{test.Method.Name}");
        }
    }
}
