using System.Collections.Generic;
using System.Linq;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdFlowTest
    {
        /// <summary>未启用的格式立即结束展示, 单独启用的插屏按档位表加载.</summary>
        internal static void OptionalFormatsAndLevels()
        {
            // 两种格式均停用时, 每次展示只结束自己的请求, 平台无加载和展示记录.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var empty = new AdFlow(new AdFlowConfig(interstitialIds: System.Array.Empty<string>()),
                loader, presenter, (_, _) => true);
            var closes = 0;
            var results = new List<AdShowResult>();
            TestAssert.That(!empty.TryPreloadRewarded() && !empty.TryPreloadInterstitial(), "空配置应跳过加载.");
            TestAssert.That(!empty.TryShowRewarded("reward", results.Add), "停用的激励应结束点击.");
            TestAssert.That(!empty.TryShowInterstitial("inter", () => closes++), "停用的插屏应结束点击.");
            TestAssert.That(closes == 1 && results.Single() == AdShowResult.Failed && loader.Requests.Count == 0 && presenter.Requests.Count == 0,
                "停用时插屏应关闭一次, 激励应失败一次.");

            // 只配置插屏. 修改调用方数组后采用决策中档, 仍使用配置时的 ID 并合并跨档重复请求.
            var ids = new[] { "base", "middle", "high" };
            var flow = new AdFlow(new AdFlowConfig(interstitialIds: ids, interstitialBoundaries: new[] { 2d }),
                loader, presenter, (_, _) => true, TestPrices.First);
            ids[1] = "changed";
            TestAssert.That(!flow.TryPreloadRewarded() && flow.TryPreloadInterstitial(), "仅插屏应发起加载.");
            TestAssert.That(!flow.TryPreloadInterstitial() && loader.Requests[1] == (AdFormat.INTER, "middle"),
                "中档加载中应合并重复请求.");
            flow.OnAdLoaded(AdFormat.INTER, "middle");
            TestAssert.That(flow.TryShowInterstitial("inter") && presenter.Requests[0].AdUnitId == "middle",
                "中档就绪后应能展示实际单元.");

            // 本地规则在中档成功后继续选中档. 基准仍在途, 因此只补中档.
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests[2] == (AdFormat.INTER, "middle"), "成功后继续选中档时只补中档.");
            flow.OnAdLoadFailed(AdFormat.INTER, "middle");
            flow.OnAdLoadFailed(AdFormat.INTER, "base");
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[0] == (AdFormat.INTER, "base"),
                "中档失败后应保留已发出的基准请求.");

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
            // 两种格式并行加载. 插屏目标失败保留已在途的兜底, 激励目标仍可独立就绪.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var flow = new AdFlow(new AdFlowConfig(new[] { "rv-backup", "rv" }, new[] { "inter-backup", "inter" }),
                loader, presenter, (format, id) => (format == AdFormat.INTER && id == "inter-backup") ||
                    (format == AdFormat.REWARDED && id == "rv"), TestPrices.First);
            flow.TryPreloadRewarded();
            flow.TryPreloadInterstitial();
            flow.OnAdLoadFailed(AdFormat.INTER, "inter");
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests[2] == (AdFormat.INTER, "inter-backup"),
                "插屏失败应复用首轮兜底请求.");
            flow.OnAdLoaded(AdFormat.INTER, "inter-backup");
            flow.OnAdLoaded(AdFormat.REWARDED, "rv");

            // 插屏占用期间激励虽已就绪仍应被拦截, 被拦截点击独立结束.
            var interCloses = 0;
            var results = new List<AdShowResult>();
            TestAssert.That(flow.TryShowInterstitial("level_complete", () => interCloses++), "插屏兜底应可展示.");
            var inter = presenter.Requests[0];
            TestAssert.That(inter.Format == AdFormat.INTER && inter.AdUnitId == "inter-backup" &&
                inter.Placement == "level_complete", "插屏应保留实际单元和版位.");
            TestAssert.That(!flow.TryShowRewarded("revive", results.Add) && results.Single() == AdShowResult.Failed,
                "插屏展示中应拒绝激励并交付一次失败结果.");

            // 插屏展示失败释放全屏权. 在新激励开始后再交付旧插屏关闭, 防止串到激励会话.
            inter.OnAdDisplayFailed();
            TestAssert.That(flow.TryShowRewarded("revive", results.Add), "插屏失败后应能立即展示已就绪激励.");
            inter.OnAdClosed();
            TestAssert.That(interCloses == 1 && results.Count == 1, "插屏迟到关闭不能影响新激励.");
            var rewarded = presenter.Requests[1];
            rewarded.OnRewardReceived();
            rewarded.OnAdClosed();
            TestAssert.That(results.SequenceEqual([AdShowResult.Failed, AdShowResult.Rewarded]), "两次请求须各自只交付一个结果.");
        }

    }
}
