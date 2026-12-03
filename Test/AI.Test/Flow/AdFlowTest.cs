using System.Linq;
using LSFramework.Ads.Configuration;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdFlowTest
    {
        /// <summary>SDK 就绪时按格式启动, 随后由原有的失败、展示及补货流程接管.</summary>
        internal static void StartupModesFollowEachFormat()
        {
            // 建立三档激励和两档插屏. 先验证构造流程本身不会提前请求广告.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(
                new[] { "rv-base", "rv-middle", "rv-high" },
                new[] { "inter-base", "inter-high" },
                rewardedStartupMode: AdStartupPreloadMode.BaseAndHighest,
                interstitialStartupMode: AdStartupPreloadMode.HighestOnly);
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            TestAssert.That(loader.Requests.Count == 0, "SDK 就绪前不能启动加载.");

            // 就绪后激励同时持有首尾两个请求, 插屏只有最高档. 普通指定档位仍合并到在途库存.
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Count == 3 &&
                loader.Requests[0] == (AdFormat.REWARDED, "rv-base") &&
                loader.Requests[1] == (AdFormat.REWARDED, "rv-high") &&
                loader.Requests[2] == (AdFormat.INTER, "inter-high"), "首轮应分别使用各格式配置的档位.");
            TestAssert.That(!flow.TryPreloadRewarded(1), "基准和最高在途时应合并普通请求.");

            // 两种最高档依次失败. 激励复用在途基准, 插屏此时才需要实际加载自己的基准.
            flow.OnAdLoadFailed(AdFormat.REWARDED, "rv-high");
            flow.OnAdLoadFailed(AdFormat.INTER, "inter-high");
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests[3] == (AdFormat.INTER, "inter-base"),
                "最高档失败后只能新增缺少的插屏基准请求.");

            // 激励基准就绪并展示后关闭. 补货仍只请求最高档, 重复就绪通知也不能重开首轮.
            flow.OnAdLoaded(AdFormat.REWARDED, "rv-base");
            TestAssert.That(flow.TryShowRewarded("reward", null) && presenter.Requests[0].AdUnitId == "rv-base",
                "最高档失败后应能展示已就绪的基准档.");
            presenter.Requests[0].OnAdClosed();
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Count == 5 && loader.Requests[4] == (AdFormat.REWARDED, "rv-high"),
                "关闭补货和重复就绪通知不能再安排启动双档.");
        }

        /// <summary>最高档先展示并关闭时立即补库, 随后到达的基准结果独立归属原请求.</summary>
        internal static void HighestCloseRefillsWhileBaseIsLoading()
        {
            // 分别从相同的双档启动状态推进基准成功和失败, 避免两个结果共享库存.
            VerifyLateBaseAfterHighestClose(true);
            VerifyLateBaseAfterHighestClose(false);
        }

        /// <summary>驱动最高档关闭后的基准回调, 核对后续请求次数和可展示的具体 ID.</summary>
        /// <param name="baseLoaded">基准档迟到的加载回调是否成功.</param>
        private static void VerifyLateBaseAfterHighestClose(bool baseLoaded)
        {
            // SDK 就绪时并发请求基准和最高档, 仅最高档先就绪并被消耗.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(new[] { "base", "high" }, null,
                AdStartupPreloadMode.BaseAndHighest, AdStartupPreloadMode.HighestOnly);
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            TestAssert.That(flow.TryShowRewarded("first", null) && presenter.Requests[0].AdUnitId == "high",
                "首展应使用先就绪的最高档.");

            // 关闭时基准仍在途, 应立即再次加载最高档. 普通预加载继续复用在途库存.
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests.Count == 3 &&
                loader.Requests[0] == (AdFormat.REWARDED, "base") &&
                loader.Requests[1] == (AdFormat.REWARDED, "high") &&
                loader.Requests[2] == (AdFormat.REWARDED, "high"), "最高档关闭后应发出独立的最高档补库请求.");
            TestAssert.That(!flow.TryPreloadRewarded(), "普通请求应继续合并到在途库存.");

            if (baseLoaded)
            {
                // 基准迟到成功可立即展示. 此时关闭基准应复用仍在途的最高档补库.
                flow.OnAdLoaded(AdFormat.REWARDED, "base");
                TestAssert.That(flow.TryShowRewarded("fallback", null) && presenter.Requests[1].AdUnitId == "base",
                    "最高档补库期间应能展示迟到就绪的基准.");
                presenter.Requests[1].OnAdClosed();
            }
            else
            {
                // 基准迟到失败只释放自己的库存, 最高档补库仍能为下次展示供货.
                flow.OnAdLoadFailed(AdFormat.REWARDED, "base");
                TestAssert.That(!flow.TryShowRewarded("waiting", null), "最高档补库完成前应暂无库存.");
            }

            // 两条回调路径中均只发出过一次补库. 最高档就绪后下一次展示应取得它.
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            TestAssert.That(loader.Requests.Count == 3 && flow.TryShowRewarded("next", null) &&
                presenter.Requests[presenter.Requests.Count - 1].AdUnitId == "high", "最高档补库应独立完成且只请求一次.");
        }

        /// <summary>关闭回调先发起最高档请求时, 随后的关闭补库应合并到该请求.</summary>
        internal static void HighestCloseReusesInFlightHighest()
        {
            // 旧双数组入口默认仅加载最高档, 便于在其释放后立刻从业务关闭回调发起普通请求.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(new[] { "base", "high" });
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            var startedInClose = false;
            TestAssert.That(flow.TryShowRewarded("first", null, () => startedInClose = flow.TryPreloadRewarded()),
                "最高档就绪后应可展示.");

            // 业务请求发生在路由补库之前. 平台应该只收到首次最高档和业务发出的最高档两条请求.
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(startedInClose && loader.Requests.Count == 2 &&
                loader.Requests[1] == (AdFormat.REWARDED, "high"), "路由应复用关闭回调已发出的最高档请求.");
        }

        /// <summary>关闭回调选中档后, 关闭补库应复用该中档请求.</summary>
        internal static void HighestCloseReusesInFlightMiddle()
        {
            // 对照旧默认配置与双档启动, 后者在关闭回调内先收到启动基准的失败结果.
            VerifyPreloadInClose(false, 1, false, "high", "middle");
            VerifyPreloadInClose(true, 1, false, "base", "high", "middle");
        }

        /// <summary>关闭回调请求最高档且同步失败时, 新兜底在途应阻止再次补最高档.</summary>
        internal static void HighestCloseReusesNewFallback()
        {
            // 双档用例的新兜底与启动基准共用 ID, 只有最初那次加载允许与最高档补库并行.
            VerifyPreloadInClose(false, null, true, "high", "high", "base");
            VerifyPreloadInClose(true, null, true, "base", "high", "high", "base");
        }

        /// <summary>启动基准成功后, 最高档关闭补库应区分已就绪和已被下次展示占用的基准库存.</summary>
        internal static void HighestCloseChecksCompletedStartupBase()
        {
            // 让双档首轮均成功. 首次展示应消耗最高档, 并保留已就绪的启动基准.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(new[] { "base", "high" }, null,
                AdStartupPreloadMode.BaseAndHighest, AdStartupPreloadMode.HighestOnly);
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "base");
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            TestAssert.That(flow.TryShowRewarded("first", null), "两档就绪时应能展示最高档.");
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[2] == (AdFormat.REWARDED, "high"),
                "仅保留就绪基准时仍应补充最高档.");

            // 再次消耗最高档, 在业务关闭回调内先取走基准展示. 已占用的基准必须阻止此次自动补库.
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            TestAssert.That(flow.TryShowRewarded("second", null, () => flow.TryShowRewarded("next", null)),
                "应能展示补库完成的最高档.");
            presenter.Requests[1].OnAdClosed();
            TestAssert.That(presenter.Requests.Count == 3 && presenter.Requests[2].AdUnitId == "base" &&
                loader.Requests.Count == 3, "关闭回调已占用基准时应复用现有库存.");
        }

        /// <summary>启动入口复用先前业务发出的基准请求时, 该请求仍按普通在途库存去重.</summary>
        internal static void StartupKeepsExistingBaseRequestOwner()
        {
            // 业务先请求基准, 再收到 SDK 就绪通知. 双档启动实际只发出最高档.
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var config = new AdFlowConfig(new[] { "base", "high" }, null,
                AdStartupPreloadMode.BaseAndHighest, AdStartupPreloadMode.HighestOnly);
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            TestAssert.That(flow.TryPreloadRewarded(0), "业务应先取得基准加载资格.");
            flow.PreloadOnSdkReady();

            // 最高档先就绪并被消耗. 业务基准一直在途, 路由不能把它当成启动请求并补最高档.
            flow.OnAdLoaded(AdFormat.REWARDED, "high");
            TestAssert.That(flow.TryShowRewarded("first", null), "最高档应能展示.");
            presenter.Requests[0].OnAdClosed();
            TestAssert.That(loader.Requests.Select(request => request.AdUnitId).SequenceEqual(new[] { "base", "high" }),
                "复用先前的业务基准后, 最高档关闭时应继续等待该请求.");
        }

        /// <summary>从首次最高档展示推进到业务预加载和自动补库, 核对完整的平台请求顺序.</summary>
        /// <param name="dualStartup">是否启动独立基准档, 并在关闭回调中先结束其加载.</param>
        /// <param name="level">业务预加载的目标下标, null 表示默认最高档.</param>
        /// <param name="failHighest">业务请求最高档时平台是否同步报告失败.</param>
        /// <param name="expectedIds">从 SDK 就绪至补库结束的全部激励请求 ID.</param>
        private static void VerifyPreloadInClose(bool dualStartup, int? level, bool failHighest, params string[] expectedIds)
        {
            // 从正常 SDK 就绪入口启动三档激励, 只让最高档就绪供本次展示消耗.
            var ids = new[] { "base", "middle", "high" };
            var config = dualStartup
                ? new AdFlowConfig(ids, null, AdStartupPreloadMode.BaseAndHighest, AdStartupPreloadMode.HighestOnly)
                : new AdFlowConfig(ids);
            var loader = new RecordingAdLoader();
            var presenter = new RecordingAdPresenter();
            var flow = new AdFlow(config, loader, presenter, (_, _) => true);
            flow.PreloadOnSdkReady();
            flow.OnAdLoaded(AdFormat.REWARDED, "high");

            // 首轮已结束发单. 仅让后续最高档同步失败, 以便在原 Load 返回前留下新兜底在途.
            if (failHighest)
            {
                loader.OnRequest = (format, id) =>
                {
                    if (id == "high")
                    {
                        flow.OnAdLoadFailed(format, id);
                    }
                };
            }

            // 先释放启动基准再从业务选档, 确保自动补库检查的是回调结束时的新请求.
            var startedInClose = false;
            TestAssert.That(flow.TryShowRewarded("first", null, () =>
            {
                if (dualStartup)
                {
                    flow.OnAdLoadFailed(AdFormat.REWARDED, "base");
                }
                startedInClose = flow.TryPreloadRewarded(level);
            }), "先就绪的最高档应能展示.");
            presenter.Requests[0].OnAdClosed();

            // 核对业务请求确实已发出, 并检查补库是否在其后多发了任何平台请求.
            var actualIds = loader.Requests.Select(request => request.AdUnitId).ToArray();
            TestAssert.That(startedInClose && actualIds.SequenceEqual(expectedIds),
                $"关闭后的请求应为 {string.Join(",", expectedIds)}, 实际为 {string.Join(",", actualIds)}.");
        }

        /// <summary>单档同步失败时只请求一次, 停用的格式不参与启动.</summary>
        internal static void SingleTierStartupIsRequestedOnce()
        {
            // 只启用插屏并选择双档策略, 让记录器在 Load 内同步报告失败, 使库存马上恢复空闲.
            var loader = new RecordingAdLoader();
            var config = new AdFlowConfig(
                rewardedIds: null,
                interstitialIds: new[] { "only" },
                rewardedStartupMode: AdStartupPreloadMode.HighestOnly,
                interstitialStartupMode: AdStartupPreloadMode.BaseAndHighest);
            var flow = new AdFlow(config, loader, new RecordingAdPresenter(), (_, _) => true);
            loader.OnRequest = flow.OnAdLoadFailed;

            // 基准与最高档重合. 即使首次 Load 返回时已空闲, 同一轮和重复就绪通知都不能重发.
            flow.PreloadOnSdkReady();
            flow.PreloadOnSdkReady();
            TestAssert.That(loader.Requests.Count == 1 && loader.Requests[0] == (AdFormat.INTER, "only"),
                "单档应仅请求一次, 停用的激励不能请求.");
        }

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

            // 旧配置未指定启动模式. SDK 就绪后再发起普通预加载, 平台应只收到一条最高档指令.
            flow.PreloadOnSdkReady();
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
