using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdFlowTest
    {
        /// <summary>未启用的格式立即结束展示, 单独启用的插屏可以按数组下标加载.</summary>
        internal static void OptionalFormatsAndLevels()
        {
            // 两种格式均停用时, 每次展示只结束自己的请求, 平台无加载和展示记录.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var empty = new AdFlow(new AdFlowConfig(interstitialIds: System.Array.Empty<string>()),
                loader, presenter, (_, _) => true);
            var closes = 0;
            var rewards = 0;
            TestAssert.That(!empty.TryPreloadRewarded() && !empty.TryPreloadInterstitial(), "空配置应跳过加载.");
            TestAssert.That(!empty.TryShowRewarded("reward", () => rewards++, () => closes++), "停用的激励应结束点击.");
            TestAssert.That(!empty.TryShowInterstitial("inter", () => closes++), "停用的插屏应结束点击.");
            TestAssert.That(closes == 2 && rewards == 0 && loader.Requests.Count == 0 && presenter.Requests.Count == 0,
                "停用期间应仅收到各自的关闭回调.");

            // 只配置插屏. 修改调用方数组后指定中档, 路由仍使用配置时的 ID 并合并跨档重复请求.
            var ids = new[] { "base", "middle", "high" };
            var flow = new AdFlow(new AdFlowConfig(interstitialIds: ids), loader, presenter, (_, _) => true);
            ids[1] = "changed";
            TestAssert.That(!flow.TryPreloadRewarded() && flow.TryPreloadInterstitial(1), "仅插屏应发起加载.");
            TestAssert.That(!flow.TryPreloadInterstitial(2) && loader.Requests[0] == (AdFormat.INTER, "middle"),
                "中档加载中应合并高档请求.");
            flow.OnAdLoaded(AdFormat.INTER, "middle");
            TestAssert.That(flow.TryShowInterstitial("inter") && presenter.Requests[0].AdUnitId == "middle",
                "中档就绪后应能展示实际单元.");

            // 关闭后按默认最高档补货. 失败直接加载基准档, 基准也失败时本轮结束.
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests[1] == (AdFormat.INTER, "high"), "关闭后应补默认最高档.");
            flow.OnAdLoadFailed(AdFormat.INTER, "high");
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[2] == (AdFormat.INTER, "base"),
                "高档失败应直接且只请求一次基准档.");

            // 仅有激励基准档时, 首次加载失败不能再次请求相同 ID.
            var single = new AdFlow(new AdFlowConfig(rewardedIds: new[] { "rv" }), loader, presenter, (_, _) => true);
            TestAssert.That(!single.TryPreloadInterstitial() && single.TryPreloadRewarded(), "单档激励应独立加载.");
            single.OnAdLoadFailed(AdFormat.REWARDED, "rv");
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests[3] == (AdFormat.REWARDED, "rv"),
                "单档失败应结束本轮.");
        }

        /// <summary>插屏目标失败后展示兜底, 展示失败时立即放行已就绪的激励.</summary>
        internal static void InterstitialFailureReleasesRewarded()
        {
            // 两种格式并行加载. 插屏目标失败只启动自己的兜底, 激励目标仍可独立就绪.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var flow = new AdFlow(new AdFlowConfig(new[] { "rv-backup", "rv" }, new[] { "inter-backup", "inter" }),
                loader, presenter, (format, id) => (format == AdFormat.INTER && id == "inter-backup") ||
                    (format == AdFormat.REWARDED && id == "rv"));
            flow.TryPreloadRewarded();
            flow.TryPreloadInterstitial();
            flow.OnAdLoadFailed(AdFormat.INTER, "inter");
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[2] == (AdFormat.INTER, "inter-backup"),
                "插屏失败应只请求插屏兜底.");
            flow.OnAdLoaded(AdFormat.INTER, "inter-backup");
            flow.OnAdLoaded(AdFormat.REWARDED, "rv");

            // 插屏占用期间激励虽已就绪仍应被拦截, 被拦截点击独立结束.
            var interCloses = 0;
            var rewardedCloses = 0;
            var rewards = 0;
            TestAssert.That(flow.TryShowInterstitial("level_complete", () => interCloses++), "插屏兜底应可展示.");
            var inter = presenter.Requests[0];
            TestAssert.That(inter.Format == AdFormat.INTER && inter.AdUnitId == "inter-backup" &&
                inter.Placement == "level_complete", "插屏应保留实际单元和版位.");
            TestAssert.That(!flow.TryShowRewarded("revive", () => rewards++, () => rewardedCloses++) &&
                rewardedCloses == 1 && rewards == 0, "插屏展示中不能同时展示激励.");

            // 插屏展示失败释放全屏权. 在新激励开始后再交付旧插屏关闭, 防止串到激励会话.
            inter.OnAdDisplayFailed();
            TestAssert.That(flow.TryShowRewarded("revive", () => rewards++, () => rewardedCloses++),
                "插屏失败后应能立即展示已就绪激励.");
            inter.OnAdClosed();
            TestAssert.That(interCloses == 1 && rewardedCloses == 1, "插屏迟到关闭不能影响新激励.");
            var rewarded = presenter.Requests[1];
            rewarded.OnRewardReceived();
            rewarded.OnAdClosed();
            TestAssert.That(rewards == 1 && rewardedCloses == 2, "激励应独立交付一次奖励和一次关闭.");
        }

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
                new AdFlowConfig(rewardedIds: new[] { fallback, target }),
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
