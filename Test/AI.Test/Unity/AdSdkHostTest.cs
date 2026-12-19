using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>从公开入口复现游戏展示提示、混用旧管理器和独立收益归因的调用顺序.</summary>
    internal static class AdSdkHostTest
    {
        /// <summary>只有实际提交才消耗首次机会, 重复查询、暂时失效和平台异常均不能触发补货.</summary>
        internal static void Readiness()
        {
            // 双格式各自备货. 平台查询可以同步重入, 重入的查询和外部全屏申请都须被拦住.
            using var game = new ProbeGame();
            game.ConfigureBothFormats();
            game.Config.Model = _ => Task.FromResult<double?>(6);
            var units = game.Units(AdFormat.INTER);
            var reentered = false;
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.IsRewardedReady(), "启动前暴露了库存.");
            game.Start();
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.IsRewardedReady(), "加载中被误判为就绪.");

            // 先只交付梯度, 平台一次否认后恢复. 若预览错误释放了库存, 恢复后将无法再次查询成功.
            game.Flow.OnAdLoaded(AdFormat.INTER, units[1]);
            game.IsReady = (_, _) => false;
            var rowCount = game.Rows.Count;
            var requestCount = game.Loader.Requests.Count;
            TestAssert.That(!AdsManager.IsInterstitialReady(), "平台明确否认时提示了广告.");
            game.Clock.AdvanceBy(TimeSpan.Zero);
            game.IsReady = (_, _) =>
            {
                reentered |= AdsManager.IsRewardedReady() || AdsManager.TryAcquireExternalFullScreen(out _);
                return true;
            };
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsInterstitialReady() &&
                game.Rows.Count == rowCount && game.Loader.Requests.Count == requestCount, "预览消耗了梯度、发单或产生了点位.");

            // 梯度查询异常时由 Base 接手, 激励也可独立预览. 最终按展示时复核的真实单元提交.
            game.IsReady = (_, id) => id == units[1] ? throw new InvalidOperationException("模拟梯度就绪查询异常.") : true;
            TestAssert.That(!AdsManager.IsInterstitialReady(), "查询异常且 Base 在途时误判就绪.");
            game.Flow.OnAdLoaded(AdFormat.INTER, units[0]);
            game.Flow.OnAdLoaded(AdFormat.REWARDED, game.Units(AdFormat.REWARDED)[0]);
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsRewardedReady() && !reentered,
                "基准兜底、激励预览或同步重入保护异常.");
            var show = game.Show(AdFormat.INTER);
            var submitted = game.Rows.Last(row => row.Name == "ls_ad_opportunity").Data;
            TestAssert.That(show.AdUnitId == units[0] && Equals(submitted["is_first_opportunity"], 1L) &&
                !AdsManager.IsRewardedReady() && !AdsManager.TryAcquireExternalFullScreen(out _), "公开预览抢占了首次机会或允许跨格式重叠.");

            // 关闭后释放全屏权, 未消费的梯度和激励库存还可以继续使用.
            game.IsReady = (_, _) => true;
            show.OnDisplayed();
            show.OnAdClosed();
            TestAssert.That(AdsManager.IsRewardedReady() && AdsManager.IsInterstitialReady(), "上轮保留的库存无法预览.");
        }

        /// <summary>模拟只接管插屏, 游戏激励关闭后重复回调以及插屏在提示期间失效.</summary>
        internal static void ExternalFullScreen()
        {
            // 游戏进入时仅配置插屏. 外部激励自行取还全屏权, 未启用的 SDK 激励不能就绪.
            using var game = new ProbeGame();
            game.Config.InterstitialIds = ["base"];
            TestAssert.That(!AdsManager.TryAcquireExternalFullScreen(out _), "初始化前允许了外部全屏占用.");
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.INTER, "base");
            TestAssert.That(AdsManager.IsInterstitialReady() && !AdsManager.IsRewardedReady(), "单格式预览错误.");

            // 旧广告展示期间真实请求应记为全屏忙. 首次释放后立即开始第二条, 旧回调不得解除新占用.
            var closed = 0;
            TestAssert.That(AdsManager.TryAcquireExternalFullScreen(out var first), "首次外部占用失败.");
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.TryAcquireExternalFullScreen(out _) &&
                !AdsManager.TryShowInterstitial("GameWin", () => closed++) && closed == 1 &&
                Equals(game.Rows.Last().Data["reject_reason"], "FullScreenBusy"), "旧激励未与新插屏互斥.");
            first.Dispose();
            TestAssert.That(AdsManager.TryAcquireExternalFullScreen(out var second), "归还后未恢复全屏权.");
            first.Dispose();
            TestAssert.That(!AdsManager.IsInterstitialReady(), "旧关闭回调释放了新的外部占用.");
            second.Dispose();

            // 游戏已开始转场, 到真正提交时平台报告过期. 此次有且仅有一次无库存机会和结束通知.
            TestAssert.That(AdsManager.IsInterstitialReady(), "外部广告结束后未恢复预览.");
            game.IsReady = (_, _) => false;
            TestAssert.That(!AdsManager.TryShowInterstitial("GameWin", () => closed++) && closed == 2 &&
                game.Presenter.Requests.Count == 0 && game.Rows.Count(row => row.Name == "ls_fail_display") == 1 &&
                Equals(game.Rows.Last().Data["reject_reason"], "NoInventory"), "提示后失效未重新复核或重复结束.");
        }

        /// <summary>同一笔加载经过展示、点击、关闭和跨轮结算时保持原关联, 宿主异常不能打断广告流程.</summary>
        internal static void ShowEvents()
        {
            // 由宿主独立订阅展示业务事件, 同时保留内存中的七点位映射. 第二次点击让订阅方主动抛错.
            using var game = new ProbeGame();
            var events = new List<AdEvent>();
            game.Config.InterstitialIds = ["base"];
            game.Config.Tracking.OnShowEvent = item =>
            {
                events.Add(item);
                if (item.Data.ClickIndex == 2)
                    throw new InvalidOperationException("模拟宿主点击处理出错.");
            };
            game.Start();
            AdsManager.UpdateGameContext(new AdShowContext { LevelId = "12", UnitId = "round-1", Flag = "daily" });
            var loadId = game.Rows.Single(row => row.Name == "ls_ad_request").Data["ad_unique_id"];
            game.Flow.OnAdLoaded(AdFormat.INTER, "base");
            var closed = 0;
            var show = game.Show(AdFormat.INTER, close: () => closed++);

            // 展示确认前的点击无效. 确认后按事件顺序编号, 时间从确认而非提交时刻算起.
            show.OnAdClicked();
            game.Clock.AdvanceBy(TimeSpan.FromMilliseconds(200));
            show.OnDisplayed();
            show.OnDisplayed();
            game.Clock.AdvanceBy(TimeSpan.FromMilliseconds(100));
            show.OnAdClicked();
            game.Clock.AdvanceBy(TimeSpan.FromMilliseconds(350));
            show.OnAdClicked();
            show.OnAdClosed();
            show.OnAdClicked();
            show.OnAdClosed();
            TestAssert.That(closed == 1 && events.Select(item => item.EventType).SequenceEqual(
                [AdEventType.ShowSucceeded, AdEventType.ShowClicked, AdEventType.ShowClicked, AdEventType.ShowClosed]),
                "展示、点击、关闭顺序或有效次数错误.");
            TestAssert.That(events[1].Data is { ClickIndex: 1, ShowDurationMs: 100 } &&
                events[2].Data is { ClickIndex: 2, ShowDurationMs: 450 } &&
                events[3].Data is { ClickIndex: null, ShowDurationMs: 450 }, "点击序号或展示时长错误.");

            // 换局后收到真实零收益和重复的正值. 宿主与七点位只能各看到一次原展示的首笔实收.
            AdsManager.UpdateGameContext(null);
            show.OnRevenuePaid(0, "Test", "exact");
            show.OnRevenuePaid(1, "Other", "estimated");
            var paid = game.Rows.Single(row => row.Name == "ad_impression").Data;
            TestAssert.That(events.Count == 5 && events.All(item => Equals(item.Data.LoadId, loadId) &&
                item.Data.ShowId == events[0].Data.ShowId && item.Data.ShowContext?.UnitId == "round-1" &&
                item.Data.Placement == "GameWin" && item.Data.AdUnitId == "base") && events[4].EventType == AdEventType.RevenuePaid &&
                events[4].Data is { RevenueUsd: 0, Network: "Test", ClickIndex: null } &&
                Equals(paid["revenue_id"], events[4].Data.RevenueId) && Equals(paid["ad_unique_id"], loadId) &&
                game.Rows.Count(row => row.Name == "ls_ad_opportunity") == 4, "业务订阅与七点位的原始关联或收入去重错误.");

            // 未确认即关闭只结束游戏. 下次正常展示时撤销授权, 再恢复后不应补发旧事件.
            game.Flow.OnAdLoaded(AdFormat.INTER, "base");
            var unseen = game.Show(AdFormat.INTER);
            unseen.OnRevenuePaid(0.2, "Test", "exact");
            unseen.OnAdClosed();
            game.Config.Tracking.CanSend = () => false;
            game.Play(AdFormat.INTER, "base", 5);
            game.Config.Tracking.CanSend = () => true;
            TestAssert.That(events.Count == 5, "未确认展示或未获授权时投递了业务事件.");
        }
    }
}
