using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Tests.AI.Test.Support;

namespace LSFramework.Ads.Tests.AI.Test.Preload
{
    internal static class AdPreloaderTest
    {
        /// <summary>连续预加载只发出一次请求；明确失败后允许再次请求, 成功后复用就绪库存.</summary>
        internal static void PreloadRetriesOnlyAfterFailure()
        {
            const AdFormat format = AdFormat.REWARDED;
            const string adUnitId = "rewarded-target";
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);

            TestAssert.That(preloader.TryPreload(format, adUnitId), "首次预加载应发出请求.");
            TestAssert.That(!preloader.TryPreload(format, adUnitId), "在途请求应合并.");
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0] == (format, adUnitId),
                "平台应只收到一次目标单元的加载指令.");
            TestAssert.That(inventory.TryGet(format, adUnitId, out var unit), "预加载应已登记库存.");
            preloader.OnAdLoadFailed(AdFormat.INTER, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Loading, "其他格式的失败回调不能释放在途请求.");
            preloader.OnAdLoaded(format, "unknown");
            TestAssert.That(!inventory.TryGet(format, "unknown", out _), "陌生成功回调不能创建库存.");

            preloader.OnAdLoadFailed(format, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Idle, "目标单元明确失败后应恢复空闲.");
            TestAssert.That(preloader.TryPreload(format, adUnitId), "失败后应可再次预加载.");
            preloader.OnAdLoaded(format, adUnitId);
            preloader.OnAdLoadFailed(format, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Ready, "重试成功后库存应就绪.");
            TestAssert.That(!preloader.TryPreload(format, adUnitId), "就绪单元应复用现有库存.");
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[1] == (format, adUnitId),
                "平台应累计收到两次目标单元的加载指令.");
        }

        /// <summary>验证发出请求时的异常保留原实例, 且该单元可在失败后重试.</summary>
        internal static void LoadExceptionReleasesInventory()
        {
            var failure = new InvalidOperationException("模拟平台加载异常");
            var loader = new RecordingAdLoader { LoadFailure = failure };
            var inventory = new AdInventory();
            var preloader = new AdPreloader(inventory, loader);
            const string adUnitId = "rewarded-throw";
            try
            {
                preloader.TryPreload(AdFormat.REWARDED, adUnitId);
            }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
            {
                loader.LoadFailure = null;
                TestAssert.That(preloader.TryPreload(AdFormat.REWARDED, adUnitId), "同步异常后应允许重试.");
                return;
            }

            TestAssert.That(false, "平台抛出的异常应原样传给调用方.");
        }
    }
}
