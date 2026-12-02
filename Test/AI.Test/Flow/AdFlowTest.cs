using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdFlowTest
    {
        /// <summary>从宿主可见的流程入口预加载, 在目标失败后展示兜底并核对关闭补货.</summary>
        internal static void TargetFailureShowsFallbackAndRefillsTarget()
        {
            // 配置独立的版位和两个单元 ID. 测试平台只允许兜底单元通过展示前的就绪复核.
            const string target = "rewarded-target";
            const string fallback = "rewarded-fallback";
            const string placement = "reward-entry";
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var flow = new AdFlow(
                new AdFlowConfig(target, fallback),
                loader,
                presenter,
                (format, id) => format == AdFormat.REWARDED && id == fallback);

            // 发起首轮加载, 在目标回调前再请求一次, 平台应只收到目标单元的一条指令.
            TestAssert.That(flow.TryPreloadRewarded(), "首次预加载应发出目标请求.");
            TestAssert.That(!flow.TryPreloadRewarded(), "目标在途时应合并重复请求.");
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0] == (AdFormat.REWARDED, target),
                "目标失败前只应加载激励目标单元.");

            // 从平台回传目标失败, 核对路由确实请求了兜底. 兜底就绪后普通预加载应复用它.
            flow.OnAdLoadFailed(AdFormat.REWARDED, target);
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[1] == (AdFormat.REWARDED, fallback),
                "目标失败后应请求激励兜底单元.");
            flow.OnAdLoaded(AdFormat.REWARDED, fallback);
            TestAssert.That(!flow.TryPreloadRewarded(), "兜底已就绪时应复用库存.");

            // 仅传业务版位申请展示, 核对平台收到的实际单元和版位, 此时尚未发奖或关闭.
            var rewards = 0;
            var closes = 0;
            TestAssert.That(flow.TryShowRewarded(placement, () => rewards++, () => closes++), "兜底就绪后应能展示.");
            TestAssert.That(presenter.Requests.Count == 1, "一次展示应只创建一个平台会话.");
            var session = presenter.Requests[0];
            TestAssert.That(session.AdUnitId == fallback && session.Placement == placement, "应在原版位展示兜底单元.");
            TestAssert.That(rewards == 0 && closes == 0, "发起展示时应等待平台回调.");

            // 按平台顺序发奖并关闭. 关闭兜底后应重新请求目标, 下一次展示重新有机会选中目标.
            session.OnRewardReceived();
            TestAssert.That(rewards == 1 && closes == 0, "兜底奖励应在关闭前独立交付.");
            session.OnAdClosed();
            TestAssert.That(closes == 1 && rewards == 1, "兜底关闭应只结束本次展示一次.");
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[2] == (AdFormat.REWARDED, target),
                "关闭兜底后应从目标单元开始补货.");
        }
    }
}
