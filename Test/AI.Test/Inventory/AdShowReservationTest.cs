using System;
using System.Collections.Generic;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Inventory
{
    internal static class AdShowReservationTest
    {
        private const AdFormat Format = AdFormat.REWARDED;
        private const string Target = "rewarded-target";
        private const string Fallback = "rewarded-fallback";
        private static readonly AdUnitRoute Route = new(Format, new[] { Fallback, Target });

        /// <summary>目标加载失败后, 第一次点击取得兜底, 紧接着的第二次点击无法重复取得同一条广告.</summary>
        internal static void TargetFailureReservesFallbackOnlyOnce()
        {
            // 从空库存启动路由. 平台复核只对激励格式的兜底返回就绪, 并记录查询次数.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var router = new AdPreloadRouter(preloader, Route, TestPrices.First);
            var checks = 0;
            var reservation = router.CreateShowReservation((format, candidateId) =>
            {
                checks++;
                return format == Format && candidateId == Fallback;
            });

            // 同时准备目标和兜底, 再让目标先失败. 在兜底回调到来前点击, 两档都不能占用或触发平台复核.
            TestAssert.That(router.TryPreload(), "应开始目标预加载.");
            preloader.OnAdLoadFailed(Format, Target);
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[0] == (Format, Fallback), "目标失败应复用已在途的兜底.");
            TestAssert.That(!reservation.TryReserveForShow(out var unit) && unit == null && checks == 0, "兜底加载中应返回无库存.");

            // 兜底成功后连续点击两次. 第一次交付兜底库存并占用, 第二次应观察到 Reserved 并直接返回失败.
            preloader.OnAdLoaded(Format, Fallback);
            TestAssert.That(reservation.TryReserveForShow(out unit), "首次就绪点击应能占用库存.");
            TestAssert.That(inventory.TryGet(Format, Fallback, out var fallback) && unit == fallback &&
                unit.State == AdUnitInventoryState.Reserved, "应交付本次占用的兜底库存实例.");
            TestAssert.That(!reservation.TryReserveForShow(out unit) && unit == null, "重复点击应失败并清空输出库存.");
            TestAssert.That(checks == 1 && loader.Requests.Count == 2, "连续点击只需复核一次且不应发起新加载.");
            TestAssert.That(inventory.TryGet(Format, Target, out var target) && target.State == AdUnitInventoryState.Idle,
                "目标加载失败后应保持空闲.");
        }

        /// <summary>两档均已加载时, 优先占用平台确认就绪的目标, 保留兜底.</summary>
        internal static void BothReadyPrefersTarget()
        {
            // 准备两条可展示的库存, 记录点击实际复核了哪个单元.
            var inventory = new AdInventory();
            var target = LoadUnit(inventory, Target);
            var fallback = LoadUnit(inventory, Fallback);
            var queries = new List<string>();
            var router = new AdPreloadRouter(new AdPreloader(inventory, new RecordingAdLoader()), Route, TestPrices.First);
            var reservation = router.CreateShowReservation((format, candidateId) =>
            {
                queries.Add(candidateId);
                return format == Format;
            });

            // 目标可用时应立即交付目标库存. 即使兜底也可展示, 本次点击也只查询和占用目标.
            TestAssert.That(reservation.TryReserveForShow(out var unit) && unit == target, "两档就绪时应交付目标库存.");
            TestAssert.That(queries.Count == 1 && queries[0] == Target, "目标可展示时只应复核目标.");
            TestAssert.That(target.State == AdUnitInventoryState.Reserved && fallback.State == AdUnitInventoryState.Ready,
                "成功取用目标后兜底应保持就绪.");
        }

        /// <summary>平台报告目标缓存已失效时仍可占用兜底, 后续预加载可以补充目标库存.</summary>
        internal static void ExpiredTargetUsesFallback()
        {
            // 两档都曾加载成功, 点击时只有兜底仍有可展示的广告.
            var inventory = new AdInventory();
            var target = LoadUnit(inventory, Target);
            var fallback = LoadUnit(inventory, Fallback);
            var router = new AdPreloadRouter(new AdPreloader(inventory, new RecordingAdLoader()), Route, TestPrices.First);
            var reservation = router.CreateShowReservation((format, candidateId) => format == Format && candidateId == Fallback);

            // 复核排除过期目标后应返回兜底库存. 展示后释放兜底, 确认过期目标允许新一轮加载.
            TestAssert.That(reservation.TryReserveForShow(out var unit) && unit == fallback, "目标已过期时应取得兜底库存.");
            TestAssert.That(target.State == AdUnitInventoryState.Idle && fallback.State == AdUnitInventoryState.Reserved,
                "平台报告目标不可用后只应占用兜底.");
            fallback.ReleaseAfterShow();
            TestAssert.That(router.TryPreload(), "已过期的库存应允许目标重新加载.");
        }

        /// <summary>目标复核抛错且兜底未登记时返回无库存, 下次点击仍可复核原目标.</summary>
        internal static void FailedReadinessQueryAllowsRetry()
        {
            // 只登记目标, 第一次查询模拟平台异常, 第二次查询恢复正常.
            var inventory = new AdInventory();
            var target = LoadUnit(inventory, Target);
            var checks = 0;
            var router = new AdPreloadRouter(new AdPreloader(inventory, new RecordingAdLoader()), Route, TestPrices.First);
            var reservation = router.CreateShowReservation((format, candidateId) =>
            {
                if (++checks == 1)
                {
                    throw new InvalidOperationException("模拟平台就绪查询异常.");
                }

                return format == Format && candidateId == Target;
            });

            // 查询异常无法确定库存过期. 第一次申请失败且不登记兜底, 第二次可以正常取用目标.
            TestAssert.That(!reservation.TryReserveForShow(out var unit) && unit == null, "异常且无兜底时应返回失败.");
            TestAssert.That(target.State == AdUnitInventoryState.Ready && !inventory.TryGet(Format, Fallback, out _),
                "查询异常应保留目标且不创建兜底库存.");
            TestAssert.That(reservation.TryReserveForShow(out unit) && unit == target, "平台查询恢复后应能取得目标.");
        }

        /// <summary>通过预加载和成功回调准备一条就绪库存.</summary>
        /// <param name="inventory">测试使用的共享库存.</param>
        /// <param name="id">需要准备的激励广告单元 ID.</param>
        /// <returns>已接收加载成功回调的库存实例.</returns>
        private static AdUnitInventory LoadUnit(AdInventory inventory, string id)
        {
            // 模拟平台接受单单元请求后回传加载成功, 供点击场景断言同一个库存实例的最终状态.
            var preloader = new AdPreloader(inventory, new RecordingAdLoader());
            TestAssert.That(preloader.TryPreload(Format, id), "测试单元应能开始加载.");
            preloader.OnAdLoaded(Format, id);
            TestAssert.That(inventory.TryGet(Format, id, out var unit), "测试单元应已登记.");
            return unit;
        }
    }
}
