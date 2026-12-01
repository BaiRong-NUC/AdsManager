using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.AI.Test
{
    internal static class AdUnitInventoryTest
    {
        /// <summary>运行库存用例。断言失败时抛出异常，进程以失败状态退出。</summary>
        public static void Main()
        {
            LateTargetLoadDoesNotChangeReservedFallback();
            AdsLog.Info($"库存测试通过：{nameof(LateTargetLoadDoesNotChangeReservedFallback)}");
            LoadCallbackFindsFallbackById();
            AdsLog.Info($"库存测试通过：{nameof(LoadCallbackFindsFallbackById)}");
        }

        /// <summary>检查测试预期，条件失败时记录原因并抛出异常，使测试进程以失败状态退出。</summary>
        /// <param name="condition">测试预期成立时为 true。</param>
        /// <param name="message">条件失败时写入日志并传递给异常的说明。</param>
        /// <exception cref="InvalidOperationException">测试预期未满足时抛出。</exception>
        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                AdsLog.Error($"断言失败：{message}");
                throw new InvalidOperationException(message);
            }
        }

        /// <summary>目标档和兜底档同时加载时，按 SDK 回传的格式和 ID 找到兜底档，只将该单元标记为就绪。</summary>
        private static void LoadCallbackFindsFallbackById()
        {
            var inventory = new AdInventory();
            var target = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-target");
            var fallback = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback");

            Assert(target.TryBeginLoad(), "目标档应能开始加载。");
            Assert(fallback.TryBeginLoad(), "兜底档应能独立加载。");
            Assert(ReferenceEquals(fallback, inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback")),
                "再次准备预加载时应取得原库存。");
            Assert(!inventory.TryGet(AdFormat.INTER, "rewarded-fallback", out _),
                "不同格式的同名 ID 不应命中激励库存。");
            Assert(!inventory.TryGet(AdFormat.REWARDED, "unknown", out _),
                "陌生 ID 的回调应查找失败。");

            Assert(inventory.TryGet(AdFormat.REWARDED, "rewarded-fallback", out var loaded),
                "应能按回调中的格式和 ID 找到兜底库存。");
            loaded.MarkLoaded();
            Assert(fallback.State == AdUnitInventoryState.Ready, "收到成功回调的兜底档应进入就绪状态。");
            Assert(target.State == AdUnitInventoryState.Loading, "目标档应继续加载。");
        }

        /// <summary>模拟玩家占用已就绪的兜底单元后，目标档才加载成功的复活场景。</summary>
        private static void LateTargetLoadDoesNotChangeReservedFallback()
        {
            var target = new AdUnitInventory(AdFormat.REWARDED, "rewarded-target");
            var fallback = new AdUnitInventory(AdFormat.REWARDED, "rewarded-fallback");

            Assert(target.TryBeginLoad(), "目标档应能开始加载。");
            Assert(fallback.TryBeginLoad(), "兜底档应能独立加载。");
            Assert(!target.TryBeginLoad(), "目标档仍在加载，应合并重复请求。");

            fallback.MarkLoaded();
            Assert(fallback.TryReserve(), "第一次点击应能占用就绪的兜底档。");
            Assert(!fallback.TryReserve(), "第二次点击不能再占用同一条广告。");

            target.MarkLoaded();
            Assert(target.State == AdUnitInventoryState.Ready, "迟到的目标档应进入就绪状态。");
            Assert(fallback.State == AdUnitInventoryState.Reserved, "兜底档应继续由本次展示占用。");

            fallback.ReleaseAfterShow();
            Assert(fallback.TryBeginLoad(), "兜底广告关闭后应能重新加载。");
            Assert(target.TryReserve(), "下一次展示应能使用目标档。");
        }
    }
}
