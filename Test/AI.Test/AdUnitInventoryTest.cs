using System;
using System.Collections.Generic;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.AI.Test
{
    internal static class AdUnitInventoryTest
    {
        /// <summary>运行库存用例. 断言失败时抛出异常, 进程以失败状态退出.</summary>
        public static void Main()
        {
            LateTargetLoadDoesNotChangeReservedFallback();
            AdsLog.Info($"库存测试通过：{nameof(LateTargetLoadDoesNotChangeReservedFallback)}");
            LoadCallbackFindsFallbackById();
            AdsLog.Info($"库存测试通过：{nameof(LoadCallbackFindsFallbackById)}");
            PreloadRetriesOnlyAfterFailure();
            AdsLog.Info($"预加载测试通过：{nameof(PreloadRetriesOnlyAfterFailure)}");
            LoadExceptionReleasesInventory();
            AdsLog.Info($"预加载测试通过：{nameof(LoadExceptionReleasesInventory)}");
        }

        /// <summary>连续预加载只发出一次请求；明确失败后允许再次请求, 成功后复用就绪库存.</summary>
        private static void PreloadRetriesOnlyAfterFailure()
        {
            const AdFormat format = AdFormat.REWARDED;
            const string adUnitId = "rewarded-target";
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);

            Assert(preloader.TryPreload(format, adUnitId), "首次预加载应发出请求.");
            Assert(!preloader.TryPreload(format, adUnitId), "在途请求应合并.");
            Assert(loader.Requests.Count == 1 && loader.Requests[0] == (format, adUnitId),
                "平台应只收到一次目标单元的加载指令.");
            Assert(inventory.TryGet(format, adUnitId, out var unit), "预加载应已登记库存.");
            preloader.OnAdLoadFailed(AdFormat.INTER, adUnitId);
            Assert(unit.State == AdUnitInventoryState.Loading, "其他格式的失败回调不能释放在途请求.");
            preloader.OnAdLoaded(format, "unknown");
            Assert(!inventory.TryGet(format, "unknown", out _), "陌生成功回调不能创建库存.");

            preloader.OnAdLoadFailed(format, adUnitId);
            Assert(unit.State == AdUnitInventoryState.Idle, "目标单元明确失败后应恢复空闲.");
            Assert(preloader.TryPreload(format, adUnitId), "失败后应可再次预加载.");
            preloader.OnAdLoaded(format, adUnitId);
            preloader.OnAdLoadFailed(format, adUnitId);
            Assert(unit.State == AdUnitInventoryState.Ready, "重试成功后库存应就绪.");
            Assert(!preloader.TryPreload(format, adUnitId), "就绪单元应复用现有库存.");
            Assert(loader.Requests.Count == 2 && loader.Requests[1] == (format, adUnitId),
                "平台应累计收到两次目标单元的加载指令.");
        }

        /// <summary>验证发出请求时的异常保留原实例, 且该单元可在失败后重试.</summary>
        private static void LoadExceptionReleasesInventory()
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
                Assert(preloader.TryPreload(AdFormat.REWARDED, adUnitId), "同步异常后应允许重试.");
                return;
            }

            Assert(false, "平台抛出的异常应原样传给调用方.");
        }

        /// <summary>记录核心发出的加载指令, 供测试核对请求次数和目标单元.</summary>
        private sealed class RecordingAdLoader : IAdLoader
        {
            public List<(AdFormat Format, string AdUnitId)> Requests { get; } = new();
            public Exception LoadFailure { private get; set; }

            /// <summary>记录一次平台加载调用, 供测试单独模拟结果回调.</summary>
            /// <param name="format">核心指定的广告格式.</param>
            /// <param name="adUnitId">核心指定的广告单元 ID.</param>
            public void Load(AdFormat format, string adUnitId)
            {
                if (LoadFailure != null)
                {
                    throw LoadFailure;
                }

                Requests.Add((format, adUnitId));
            }
        }

        /// <summary>检查测试预期, 条件失败时记录原因并抛出异常, 使测试进程以失败状态退出.</summary>
        /// <param name="condition">测试预期成立时为 true.</param>
        /// <param name="message">条件失败时写入日志并传递给异常的说明.</param>
        /// <exception cref="InvalidOperationException">测试预期未满足时抛出.</exception>
        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                AdsLog.Error($"断言失败：{message}");
                throw new InvalidOperationException(message);
            }
        }

        /// <summary>目标档和兜底档同时加载时, 按 SDK 回传的格式和 ID 找到兜底档, 只将该单元标记为就绪.</summary>
        private static void LoadCallbackFindsFallbackById()
        {
            var inventory = new AdInventory();
            var target = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-target");
            var fallback = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback");

            Assert(target.TryBeginLoad(), "目标档应能开始加载.");
            Assert(fallback.TryBeginLoad(), "兜底档应能独立加载.");
            Assert(ReferenceEquals(fallback, inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback")),
                "再次准备预加载时应取得原库存.");
            Assert(!inventory.TryGet(AdFormat.INTER, "rewarded-fallback", out _),
                "不同格式的同名 ID 不应命中激励库存.");
            Assert(!inventory.TryGet(AdFormat.REWARDED, "unknown", out _),
                "陌生 ID 的回调应查找失败.");

            Assert(inventory.TryGet(AdFormat.REWARDED, "rewarded-fallback", out var loaded),
                "应能按回调中的格式和 ID 找到兜底库存.");
            loaded.MarkLoaded();
            Assert(fallback.State == AdUnitInventoryState.Ready, "收到成功回调的兜底档应进入就绪状态.");
            Assert(target.State == AdUnitInventoryState.Loading, "目标档应继续加载.");
        }

        /// <summary>模拟玩家占用已就绪的兜底单元后, 目标档才加载成功的复活场景.</summary>
        private static void LateTargetLoadDoesNotChangeReservedFallback()
        {
            var target = new AdUnitInventory(AdFormat.REWARDED, "rewarded-target");
            var fallback = new AdUnitInventory(AdFormat.REWARDED, "rewarded-fallback");

            Assert(target.TryBeginLoad(), "目标档应能开始加载.");
            Assert(fallback.TryBeginLoad(), "兜底档应能独立加载.");
            Assert(!target.TryBeginLoad(), "目标档仍在加载, 应合并重复请求.");

            fallback.MarkLoaded();
            Assert(fallback.TryReserve(), "第一次点击应能占用就绪的兜底档.");
            Assert(!fallback.TryReserve(), "第二次点击不能再占用同一条广告.");

            target.MarkLoaded();
            Assert(target.State == AdUnitInventoryState.Ready, "迟到的目标档应进入就绪状态.");
            Assert(fallback.State == AdUnitInventoryState.Reserved, "兜底档应继续由本次展示占用.");

            fallback.ReleaseAfterShow();
            Assert(fallback.TryBeginLoad(), "兜底广告关闭后应能重新加载.");
            Assert(target.TryReserve(), "下一次展示应能使用目标档.");
        }
    }
}
