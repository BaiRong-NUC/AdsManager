using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>通过游戏公开入口验证展示提示、双格式互斥和收益归属.</summary>
    internal static class AdSdkHostTest
    {
        /// <summary>只有实际提交才消耗首次机会, 重复查询、暂时失效和平台异常均不能触发补货.</summary>
        internal static void Readiness()
        {
            // 双格式各自备货. 库存未就绪前, 两个预览入口均返回 false.
            using var game = new ProbeGame();
            game.ConfigureBothFormats();
            game.Config.Model = _ => Task.FromResult<double?>(6);
            var units = game.Units(AdFormat.INTER);
            var reentered = false;
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.IsRewardedReady(), "启动前暴露了库存.");
            game.Start();
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.IsRewardedReady(), "加载中被误判为就绪.");

            // 插屏只交付梯度, 激励交付基准. 若预览错误释放了库存, 平台恢复后将无法再次查询成功.
            game.Flow.OnAdLoaded(AdFormat.INTER, units[1]);
            game.Flow.OnAdLoaded(AdFormat.REWARDED, game.Units(AdFormat.REWARDED)[0]);
            game.IsReady = (_, _) => false;
            var rowCount = game.Rows.Count;
            var requestCount = game.Loader.Requests.Count;
            TestAssert.That(!AdsManager.IsInterstitialReady(), "平台明确否认时提示了广告.");
            game.Clock.AdvanceBy(TimeSpan.Zero);
            // 插屏查询中再次预览有货的激励, 只有重入保护生效时才会返回 false.
            game.IsReady = (format, _) =>
            {
                if (format == AdFormat.INTER)
                    reentered |= AdsManager.IsRewardedReady();
                return true;
            };
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsInterstitialReady() &&
                game.Rows.Count == rowCount && game.Loader.Requests.Count == requestCount, "预览消耗了梯度、发单或产生了点位.");

            // 梯度查询异常时由 Base 接手, 激励也可独立预览. 最终按展示时复核的真实单元提交.
            game.IsReady = (_, id) => id == units[1] ? throw new InvalidOperationException("模拟梯度就绪查询异常.") : true;
            TestAssert.That(!AdsManager.IsInterstitialReady(), "查询异常且 Base 在途时误判就绪.");
            game.Flow.OnAdLoaded(AdFormat.INTER, units[0]);
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsRewardedReady() && !reentered,
                "基准兜底、激励预览或同步重入保护异常.");
            var show = game.Show(AdFormat.INTER);
            var submitted = game.Rows.Last(row => row.Name == "ls_ad_opportunity").Data;
            TestAssert.That(show.AdUnitId == units[0] && Equals(submitted["is_first_opportunity"], 1L) &&
                !AdsManager.IsRewardedReady(), "公开预览抢占了首次机会或允许跨格式重叠.");

            // 关闭后释放全屏权, 未消费的梯度和激励库存还可以继续使用.
            game.IsReady = (_, _) => true;
            show.OnDisplayed();
            show.OnAdClosed();
            TestAssert.That(AdsManager.IsRewardedReady() && AdsManager.IsInterstitialReady(), "上轮保留的库存无法预览.");
        }

        /// <summary>激励展示期间拦截插屏, 关闭后允许提示, 真正提交时再次核对库存.</summary>
        internal static void ShowAfterPreview()
        {
            // 同一次初始化启用两种格式, 让两个入口都持有可展示的基准库存.
            using var game = new ProbeGame();
            game.Config.InterstitialIds = ["base"];
            game.Config.RewardedIds = ["reward"];
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.INTER, "base");
            game.Flow.OnAdLoaded(AdFormat.REWARDED, "reward");
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsRewardedReady(), "双格式基准预览错误.");

            // 激励先展示. 插屏预览和正式请求都应被拦住, 仅正式请求记录一次全屏忙并结束.
            var rewarded = game.Show(AdFormat.REWARDED);
            rewarded.OnDisplayed();
            var closed = 0;
            TestAssert.That(!AdsManager.IsInterstitialReady() && !AdsManager.TryShowInterstitial("GameWin", () => closed++) &&
                closed == 1 && Equals(game.Rows.Last().Data["reject_reason"], "FullScreenBusy"), "激励展示期间未拦截插屏.");

            // 激励关闭后允许插屏提示. 提示期间平台库存失效, 再次提交须结束请求且不能调用平台展示.
            rewarded.OnAdClosed();
            TestAssert.That(AdsManager.IsInterstitialReady(), "激励关闭后未恢复插屏预览.");
            game.IsReady = (_, _) => false;
            TestAssert.That(!AdsManager.TryShowInterstitial("GameWin", () => closed++) && closed == 2 &&
                game.Presenter.Requests.Count == 1 && game.Rows.Count(row => row.Name == "ls_fail_display") == 1 &&
                Equals(game.Rows.Last().Data["reject_reason"], "NoInventory"), "提示后失效未重新复核或重复结束.");
        }

        /// <summary>从公开入口区分无效请求、已获奖和主动关闭, 结果回调中可重新展示.</summary>
        internal static void RewardedResults()
        {
            // 单次请求只有一份结果. 空版位、无库存分别立即失败.
            using var game = new ProbeGame();
            game.Config.RewardedIds = ["rv"];
            game.Start();
            var results = new List<AdShowResult>();
            TestAssert.That(!AdsManager.TryShowRewarded(" ", results.Add) && !AdsManager.TryShowRewarded("Revive", results.Add) &&
                results.SequenceEqual([AdShowResult.Failed, AdShowResult.Failed]), "无效请求或无货未返回失败.");

            // 确认奖励后仍要等关闭. 关闭通知内复用同一单元并模拟游戏逻辑抛错, 原会话不得再次结束.
            var flow = game.Flow;
            flow.OnAdLoaded(AdFormat.REWARDED, "rv");
            var restarted = false;
            var first = game.Show(AdFormat.REWARDED, result =>
            {
                results.Add(result);
                flow.OnAdLoaded(AdFormat.REWARDED, "rv");
                restarted = AdsManager.TryShowRewarded("Revive", results.Add);
                throw new InvalidOperationException("模拟游戏处理奖励后抛错.");
            });
            first.OnDisplayed();
            first.OnRewardReceived();
            TestAssert.That(AdsManager.IsFullScreenBusy && results.Count == 2, "确认奖励时提前释放互斥或通知了游戏.");
            first.OnAdClosed();
            first.OnAdClosed();
            first.OnRewardReceived();
            TestAssert.That(restarted && results.Count == 3 && results.Last() == AdShowResult.Rewarded,
                "结算未释放全屏权、重复发奖或阻止了重入展示.");

            // 第二场主动关闭, 最终结果必须属于它自己的请求.
            var second = game.Presenter.Requests.Last();
            second.OnDisplayed();
            second.OnAdClosed();
            TestAssert.That(!AdsManager.IsFullScreenBusy && results.Count == 4 && results.Last() == AdShowResult.Dismissed,
                "第二场提前退出被误判为获奖、失败或未释放互斥.");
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
