using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Tests.Support;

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

            // 用模拟平台记录发给 SDK 的加载指令, 通过列表区分业务调用次数和平台请求次数.
            var loader = new RecordingAdLoader();

            // 使用实际的预加载器, 后续模拟的平台回调也交给同一实例处理.
            var preloader = new AdPreloader(inventory, loader);

            // 在平台回调前连续请求同一单元. 第一次占用加载资格, 第二次应复用在途请求.
            // 同时检查平台收到了几次调用以及收到的格式和 ID, 防止只看返回值而漏掉重复或发错的请求.
            TestAssert.That(preloader.TryPreload(format, adUnitId), "首次预加载应发出请求.");
            TestAssert.That(!preloader.TryPreload(format, adUnitId), "在途请求应合并.");
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0] == (format, adUnitId),
                "平台应只收到一次目标单元的加载指令.");

            // 取出正在加载的激励库存, 故意用相同 ID 发来插屏失败回调. 只按 ID 匹配会错误释放这份库存.
            TestAssert.That(inventory.TryGet(format, adUnitId, out var unit), "预加载应已登记库存.");
            preloader.OnAdLoadFailed(AdFormat.INTER, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Loading, "其他格式的失败回调不能释放在途请求.");

            // 这次格式正确, 但 ID 从未请求过. 成功回调应被忽略, 避免凭空登记一个广告单元.
            preloader.OnAdLoaded(format, "unknown");
            TestAssert.That(!inventory.TryGet(format, "unknown", out _), "陌生成功回调不能创建库存.");

            // 现在才模拟目标激励单元自身的失败. 它应从 Loading 回到 Idle, 让下一次预加载能再次发出请求.
            preloader.OnAdLoadFailed(format, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Idle, "目标单元明确失败后应恢复空闲.");
            TestAssert.That(preloader.TryPreload(format, adUnitId), "失败后应可再次预加载.");

            // 重试先收到成功回调, 随后又收到失败回调. 此时已经有可用广告, 后到的失败回调应保留 Ready 状态.
            preloader.OnAdLoaded(format, adUnitId);
            preloader.OnAdLoadFailed(format, adUnitId);
            TestAssert.That(unit.State == AdUnitInventoryState.Ready, "重试成功后库存应就绪.");

            // 再次触发预加载时已有就绪库存. 平台记录里应只有首次请求和失败后的那一次重试.
            TestAssert.That(!preloader.TryPreload(format, adUnitId), "就绪单元应复用现有库存.");
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[1] == (format, adUnitId),
                "平台应累计收到两次目标单元的加载指令.");
        }

        /// <summary>验证发出请求时的异常保留原实例, 且该单元可在失败后重试.</summary>
        internal static void LoadExceptionReleasesInventory()
        {
            // 让模拟平台在 Load 调用期间直接抛出指定异常. 请求未能发出, 后续也不会有失败回调来释放库存.
            var failure = new InvalidOperationException("模拟平台加载异常");
            var loader = new RecordingAdLoader { LoadFailure = failure };
            var inventory = new AdInventory();
            var preloader = new AdPreloader(inventory, loader);
            const string adUnitId = "rewarded-throw";

            // 只接收预先设置的异常实例, 验证调用方能拿到原始异常. 其他异常会直接使测试失败.
            try
            {
                preloader.TryPreload(AdFormat.REWARDED, adUnitId);
            }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
            {
                // 解除模拟故障后立即重试. 同一单元能再次发出请求, 说明库存没有卡在 Loading.
                loader.LoadFailure = null;
                TestAssert.That(preloader.TryPreload(AdFormat.REWARDED, adUnitId), "同步异常后应允许重试.");
                return;
            }

            // 如果预加载器吞掉异常, 调用会正常返回并走到这里.
            TestAssert.That(false, "平台抛出的异常应原样传给调用方.");
        }
    }
}
