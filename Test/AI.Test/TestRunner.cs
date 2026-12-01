using System;
using LSFramework.Ads.Tests.AI.Test.Inventory;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.AI.Test
{
    internal static class TestRunner
    {
        /// <summary>依次运行库存和预加载用例. 用例抛出异常时, 测试进程以失败状态退出.</summary>
        public static void Main()
        {
            Run("库存", AdUnitInventoryTest.LateTargetLoadDoesNotChangeReservedFallback);
            Run("库存", AdInventoryTest.LoadCallbackFindsFallbackById);
            Run("预加载", AdPreloaderTest.PreloadRetriesOnlyAfterFailure);
            Run("预加载", AdPreloaderTest.LoadExceptionReleasesInventory);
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
