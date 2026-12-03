using System;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Unity;
// using LSFramework.Ads.Tests.AI.Test.Inventory;
// using LSFramework.Ads.Tests.AI.Test.Preload;
// using LSFramework.Ads.Tests.AI.Test.Routing;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests
{
    internal static class TestRunner
    {
        /// <summary>依次运行启用的广告用例. 用例抛出异常时, 测试进程以失败状态退出.</summary>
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
            // Run("展示占用", AdShowReservationTest.TargetFailureReservesFallbackOnlyOnce);
            // Run("展示占用", AdShowReservationTest.BothReadyPrefersTarget);
            // Run("展示占用", AdShowReservationTest.ExpiredTargetUsesFallback);
            // Run("展示占用", AdShowReservationTest.FailedReadinessQueryAllowsRetry);

            // 从占用走到平台展示, 验证复活版位、全屏互斥、奖励和各种结束路径.
            // Run("展示流程", AdShowFlowTest.TargetFailureShowsFallbackForRevive);
            // Run("展示流程", AdShowFlowTest.FullScreenBlocksSecondRequestBeforeReservation);
            // Run("展示流程", AdShowFlowTest.ShowExceptionReleasesOnlyItsOwnSession);

            // 通过宿主可用的流程入口验证目标加载失败后的兜底展示和关闭补货.
            Run("广告流程", AdFlowTest.TargetFailureShowsFallbackAndRefillsTarget);
            Run("插屏与激励", AdFlowTest.InterstitialFailureReleasesRewarded);
            Run("可选格式与档位", AdFlowTest.OptionalFormatsAndLevels);

            // 从 SDK 就绪入口核对分格式档位、失败降级和单档去重.
            Run("启动预加载", AdFlowTest.StartupModesFollowEachFormat);
            Run("启动预加载", AdFlowTest.SingleTierStartupIsRequestedOnce);
            Run("关闭补库", AdFlowTest.HighestCloseRefillsWhileBaseIsLoading);
            Run("关闭补库", AdFlowTest.HighestCloseReusesInFlightHighest);
            Run("关闭补库", AdFlowTest.HighestCloseReusesNewFallback);
            Run("关闭补库", AdFlowTest.HighestCloseReusesInFlightMiddle);
            Run("关闭补库", AdFlowTest.HighestCloseChecksCompletedStartupBase);
            Run("关闭补库", AdFlowTest.StartupKeepsExistingBaseRequestOwner);

            // 从游戏公开入口逐步推进模拟平台, 核对未就绪点击和奖励前后的结束通知.
            Run("配置兼容", UnityAdsManagerTest.LegacyConfigConstructorsKeepOptionalIds);
            Run("Unity 接入", UnityAdsManagerTest.ReviveOnMainThread);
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
