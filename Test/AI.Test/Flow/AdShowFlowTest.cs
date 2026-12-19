using System;
using System.Collections.Generic;
using System.Linq;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    internal static class AdShowFlowTest
    {
        private const string Placement = "level_revive";
        private static readonly AdUnitConfig Route = new(AdFormat.REWARDED, new[] { "rewarded-fallback", "rewarded-target" }); // 双档测试配置.

        /// <summary>从目标加载失败走到兜底展示关闭, 核对下一轮加载顺序和重复关闭的处理.</summary>
        internal static void TargetFailureShowsFallbackForRevive()
        {
            // 启动真实的备货流程, 分别准备目标和兜底并模拟目标失败. 此时点击应直接返回无货.
            var inventory = new AdInventory();
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var reservation = new AdPreloadFlow(preloader, Route, (_, _) => true, TestPrices.First);
            var platform = new RecordingAdPresenter();
            var flow = new AdShowFlow(platform);
            var results = new List<AdShowResult>();
            TestAssert.That(reservation.TryPreload(), "应开始目标预加载.");
            preloader.OnAdLoadFailed(Route.Format, Route.AdUnitIds[1]);
            TestAssert.That(!flow.TryShow(reservation, Placement) && !flow.IsFullScreenBusy, "兜底在途时应返回无货并放行下次点击.");

            // 兜底就绪后点击复活, 核对平台恰好收到一次展示且使用兜底 ID.
            preloader.OnAdLoaded(Route.Format, Route.AdUnitIds[0]);
            TestAssert.That(flow.TryShow(reservation, Placement, results.Add), "兜底就绪后应能发起展示.");
            TestAssert.That(platform.Requests.Count == 1, "从无货到就绪平台应只收到一次 Show.");
            var show = platform.Requests[0];
            TestAssert.That((show.Format, show.AdUnitId, show.Placement) == (AdFormat.REWARDED, "rewarded-fallback", "level_revive"),
                "平台应收到激励格式、实际兜底 ID 和复活版位.");
            TestAssert.That(inventory.TryGet(show.Format, show.AdUnitId, out var fallback) && fallback.State == AdUnitInventoryState.Reserved,
                "关闭回调前兜底应保持占用.");
            TestAssert.That(flow.IsFullScreenBusy && results.Count == 0, "发起展示应持有全屏权并等待奖励回调.");

            // 记录平台收到新加载时的占用状态, 以便验证释放动作发生在调用 Load 之前.
            var releasedBeforeLoad = false;
            loader.OnRequest = (_, _) => releasedBeforeLoad = fallback.State != AdUnitInventoryState.Reserved && !flow.IsFullScreenBusy;
            TestAssert.That(loader.Requests.Count == 2, "关闭前应只有首轮目标和兜底两次加载.");

            // 玩家提前关闭, 平台没有报告奖励. 关闭应准备下一轮目标, 迟到的奖励不能复活玩家.
            show.OnDisplayed();
            show.OnAdClosed();
            show.OnRewardReceived();
            TestAssert.That(releasedBeforeLoad, "平台收到关闭后的加载时, 兜底和全屏权都应已释放.");
            TestAssert.That(loader.Requests.Count == 4 && loader.Requests[2] == (Route.Format, Route.AdUnitIds[0]) &&
                loader.Requests[3] == (Route.Format, Route.AdUnitIds[1]), "同档预测且未启用退避时应先补基准再补目标.");
            TestAssert.That(results.Single() == AdShowResult.Dismissed, "提前关闭不能补发奖励.");

            // 让新一轮基准失败再重复投递旧关闭. 两档均空闲时, 能排除库存去重掩盖重复补货的情况.
            preloader.OnAdLoadFailed(Route.Format, Route.AdUnitIds[1]);
            preloader.OnAdLoadFailed(Route.Format, Route.AdUnitIds[0]);
            show.OnAdClosed();
            TestAssert.That(loader.Requests.Count == 4, "重复关闭不能再次补货.");
        }

        /// <summary>拦截跨格式重入, 首次激励确认保留至会话结束时交付.</summary>
        internal static void FullScreenBlocksSecondRequestBeforeReservation()
        {
            // 准备目标、兜底和另一格式的库存. 查询目标期间模拟另一入口重入, 检查互斥是否早于选档.
            var inventory = new AdInventory();
            var platform = new RecordingAdPresenter();
            var flow = new AdShowFlow(platform);

            // 两种格式共用库存和平台加载器, 各自独立补货.
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var otherRoute = new AdUnitConfig(AdFormat.INTER, new[] { "inter-fallback", "inter-target" });
            var other = new AdPreloadFlow(preloader, otherRoute, (_, _) => true, TestPrices.First);
            var target = PrepareUnit(inventory, Route.Format, Route.AdUnitIds[1]);
            var fallback = PrepareUnit(inventory, Route.Format, Route.AdUnitIds[0]);
            var inter = PrepareUnit(inventory, otherRoute.Format, otherRoute.AdUnitIds[1]);
            var reentered = false;
            var reservation = new AdPreloadFlow(preloader, Route, (_, _) =>
            {
                // 复核库存期间已经持有全屏权, 再次请求应被拦住.
                reentered = flow.TryShow(other, "level_end");
                return true;
            }, TestPrices.First);

            // 平台在 Show 内同步回传两次奖励. 只锁定首次确认, 游戏仍需等待本次会话结束.
            var results = new List<AdShowResult>();
            platform.OnShow = show =>
            {
                show.OnRewardReceived();
                show.OnRewardReceived();
            };
            TestAssert.That(flow.TryShow(reservation, Placement, results.Add), "首次点击应发出目标展示.");
            TestAssert.That(!reentered && results.Count == 0 && flow.IsFullScreenBusy, "查询重入或奖励提前结束了请求.");

            // 展示中再次点击复活或插屏, 都不能取走另一条就绪库存. 失败回调到达后才允许插屏展示.
            TestAssert.That(!flow.TryShow(reservation, Placement) && !flow.TryShow(other, "level_end"), "展示中应拒绝所有全屏请求.");
            TestAssert.That(platform.Requests.Count == 1 && fallback.State == AdUnitInventoryState.Ready && inter.State == AdUnitInventoryState.Ready,
                "被拦截的请求不应调用 Show 或占用兜底和插屏.");
            platform.Requests[0].OnAdDisplayFailed();
            TestAssert.That(results.Single() == AdShowResult.Rewarded, "后到的失败不能撤销已确认奖励.");
            TestAssert.That(target.State == AdUnitInventoryState.Idle && !flow.IsFullScreenBusy, "展示失败应释放目标和全屏权.");
            TestAssert.That(flow.TryShow(other, "level_end"), "释放后其他格式应能取得全屏权.");

            // 激励展示失败后补到的关闭不能启动加载. 插屏正常关闭后只补插屏目标.
            platform.Requests[0].OnAdClosed();
            platform.Requests[1].OnAdClosed();
            TestAssert.That(loader.Requests.Count == 2 && loader.Requests[1] == (otherRoute.Format, otherRoute.AdUnitIds[1]),
                "插屏关闭后应只补充插屏库存.");

            // 再准备一条激励目标. 关闭后应只新增一次激励目标加载, 并保留已有兜底.
            PrepareUnit(inventory, Route.Format, Route.AdUnitIds[1]);
            TestAssert.That(flow.TryShow(reservation, Placement), "激励目标应能再次展示.");
            var targetShow = platform.Requests[2];
            TestAssert.That(targetShow.AdUnitId == Route.AdUnitIds[1], "两档就绪时应优先展示激励目标.");
            targetShow.OnAdClosed();
            TestAssert.That(loader.Requests.Count == 3 && loader.Requests[2] == (Route.Format, Route.AdUnitIds[1]),
                "目标关闭后平台应只收到一次新的激励目标加载.");
            TestAssert.That(target.State == AdUnitInventoryState.Loading && fallback.State == AdUnitInventoryState.Ready,
                "目标补货期间兜底应保持就绪.");

            // 等目标补货失败后再重复投递旧关闭. 此时目标已可重新加载, 能检出旧关闭触发的额外请求.
            preloader.OnAdLoadFailed(Route.Format, Route.AdUnitIds[1]);
            targetShow.OnAdClosed();
            TestAssert.That(loader.Requests.Count == 3, "目标失败和重复关闭都不应再发起加载.");
            TestAssert.That(flow.TryShow(reservation, Placement) && platform.Requests[3].AdUnitId == Route.AdUnitIds[0],
                "目标补货失败后下一次点击应能直接展示原有兜底.");
        }

        /// <summary>平台调用抛错后可复用同一单元, 旧会话的异常清理和迟到回调不能结束新展示.</summary>
        internal static void ShowExceptionReleasesOnlyItsOwnSession()
        {
            // 第一次平台调用直接抛错, 核对请求结果和两种占用的恢复状态.
            var inventory = new AdInventory();
            var unit = PrepareUnit(inventory, Route.Format, Route.AdUnitIds[1]);
            var loader = new RecordingAdLoader();
            var preloader = new AdPreloader(inventory, loader);
            var reservation = new AdPreloadFlow(preloader, Route, (_, _) => true, TestPrices.First);
            var platform = new RecordingAdPresenter();
            var flow = new AdShowFlow(platform);
            platform.OnShow = _ => throw new InvalidOperationException("模拟 Show 抛错.");
            TestAssert.That(!flow.TryShow(reservation, Placement), "Show 抛错应返回 false.");
            TestAssert.That(unit.State == AdUnitInventoryState.Idle && !flow.IsFullScreenBusy, "Show 抛错后应能重新加载和展示.");

            // 第二次 Show 同步关闭, 重新加载同一单元并发起第三次展示后才抛错. 清理必须针对第二次会话.
            PrepareUnit(inventory, Route.Format, Route.AdUnitIds[1]);
            var nextStarted = false;
            platform.OnShow = show =>
            {
                show.OnAdClosed();
                preloader.OnAdLoaded(Route.Format, Route.AdUnitIds[1]);
                platform.OnShow = null;
                nextStarted = flow.TryShow(reservation, Placement);
                throw new InvalidOperationException("模拟同步关闭后 Show 抛错.");
            };
            var closes = 0;
            TestAssert.That(!flow.TryShow(reservation, Placement, _ => closes++) && nextStarted, "同步关闭应允许下一次展示立即开始.");
            TestAssert.That(closes == 1, "同步关闭后 Show 再抛错也只能交付一次关闭.");

            // 原会话迟到的终态回调也不能释放正在展示的同一 ID, 只有第三次会话自己的关闭才有效.
            platform.Requests[0].OnAdClosed();
            platform.Requests[1].OnAdDisplayFailed();
            TestAssert.That(unit.State == AdUnitInventoryState.Reserved && flow.IsFullScreenBusy, "旧会话清理不能释放新占用.");
            // 第三次展示关闭后最低梯度加载抛错. 已在途的基准接手, 手动预加载不能重发最低档.
            loader.LoadFailure = new InvalidOperationException("模拟关闭后 Load 抛错.");
            platform.Requests[2].OnAdClosed();
            TestAssert.That(unit.State == AdUnitInventoryState.Idle && !flow.IsFullScreenBusy, "当前会话关闭后应释放占用.");
            loader.LoadFailure = null;
            TestAssert.That(!reservation.TryPreload(), "最低档失败后手动预加载重发了梯度.");

            // 基准就绪后可以继续展示, 只有该次关闭推进下一轮时才能再次加载原梯度.
            preloader.OnAdLoaded(Route.Format, Route.AdUnitIds[0]);
            TestAssert.That(flow.TryShow(reservation, Placement) && platform.Requests[3].AdUnitId == Route.AdUnitIds[0],
                "最低档失败后基准未接手.");
            platform.Requests[3].OnAdClosed();
            TestAssert.That(unit.State == AdUnitInventoryState.Loading, "进入新轮后未恢复梯度请求.");
        }

        /// <summary>模拟指定单元完成一轮预加载, 返回原库存供场景跟踪状态.</summary>
        /// <param name="inventory">场景共用的库存.</param>
        /// <param name="format">测试单元的广告格式.</param>
        /// <param name="id">测试单元的实际 ID.</param>
        /// <returns>本轮已就绪的库存实例.</returns>
        private static AdUnitInventory PrepareUnit(AdInventory inventory, AdFormat format, string id)
        {
            // 每轮都从空闲加载到就绪, 以便检查上一次展示是否真正释放了此单元.
            var unit = inventory.GetOrCreate(format, id);
            TestAssert.That(unit.TryBeginLoad(), "准备测试库存时单元应空闲.");
            unit.MarkLoaded();
            return unit;
        }
    }
}
