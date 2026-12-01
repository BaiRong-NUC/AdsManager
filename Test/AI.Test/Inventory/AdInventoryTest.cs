using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Tests.AI.Test.Support;

namespace LSFramework.Ads.Tests.AI.Test.Inventory
{
    internal static class AdInventoryTest
    {
        /// <summary>目标档和兜底档同时加载时, 按 SDK 回传的格式和 ID 找到兜底档, 只将该单元标记为就绪.</summary>
        internal static void LoadCallbackFindsFallbackById()
        {
            // 为同一种激励格式准备两个 ID, 模拟目标档和兜底档同时等待平台回调.
            var inventory = new AdInventory();
            var target = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-target");
            var fallback = inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback");

            TestAssert.That(target.TryBeginLoad(), "目标档应能开始加载.");
            TestAssert.That(fallback.TryBeginLoad(), "兜底档应能独立加载.");

            // 再次查询兜底单元必须拿到原对象, 否则回调更新的状态无法被之前持有库存的调用方看到.
            TestAssert.That(ReferenceEquals(fallback, inventory.GetOrCreate(AdFormat.REWARDED, "rewarded-fallback")),
                "再次准备预加载时应取得原库存.");

            // 分别换掉格式和 ID, 验证只匹配其中一项时无法找到这份库存.
            TestAssert.That(!inventory.TryGet(AdFormat.INTER, "rewarded-fallback", out _),
                "不同格式的同名 ID 不应命中激励库存.");
            TestAssert.That(!inventory.TryGet(AdFormat.REWARDED, "unknown", out _),
                "陌生 ID 的回调应查找失败.");

            // 模拟兜底档先返回成功. 通过回调找到的对象更新状态后, 分别检查两档库存是否独立.
            TestAssert.That(inventory.TryGet(AdFormat.REWARDED, "rewarded-fallback", out var loaded),
                "应能按回调中的格式和 ID 找到兜底库存.");
            loaded.MarkLoaded();
            TestAssert.That(fallback.State == AdUnitInventoryState.Ready, "收到成功回调的兜底档应进入就绪状态.");
            TestAssert.That(target.State == AdUnitInventoryState.Loading, "目标档应继续加载.");
        }
    }
}
