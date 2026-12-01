using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Tests.AI.Test.Support;

namespace LSFramework.Ads.Tests.AI.Test.Inventory
{
    internal static class AdUnitInventoryTest
    {
        /// <summary>模拟玩家占用已就绪的兜底单元后, 目标档才加载成功的复活场景.</summary>
        internal static void LateTargetLoadDoesNotChangeReservedFallback()
        {
            var target = new AdUnitInventory(AdFormat.REWARDED, "rewarded-target");
            var fallback = new AdUnitInventory(AdFormat.REWARDED, "rewarded-fallback");

            TestAssert.That(target.TryBeginLoad(), "目标档应能开始加载.");
            TestAssert.That(fallback.TryBeginLoad(), "兜底档应能独立加载.");
            TestAssert.That(!target.TryBeginLoad(), "目标档仍在加载, 应合并重复请求.");

            fallback.MarkLoaded();
            TestAssert.That(fallback.TryReserve(), "第一次点击应能占用就绪的兜底档.");
            TestAssert.That(!fallback.TryReserve(), "第二次点击不能再占用同一条广告.");

            target.MarkLoaded();
            TestAssert.That(target.State == AdUnitInventoryState.Ready, "迟到的目标档应进入就绪状态.");
            TestAssert.That(fallback.State == AdUnitInventoryState.Reserved, "兜底档应继续由本次展示占用.");

            fallback.ReleaseAfterShow();
            TestAssert.That(fallback.TryBeginLoad(), "兜底广告关闭后应能重新加载.");
            TestAssert.That(target.TryReserve(), "下一次展示应能使用目标档.");
        }
    }
}
