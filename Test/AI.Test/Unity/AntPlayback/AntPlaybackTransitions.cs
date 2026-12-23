#if UNITY_5_3_OR_NEWER
using System.Linq;
using AntGame;
using AntGame.LiveOps.Treetop;
using AntGame.Sdk.Ads;
using AntGame.UI;
using Core.Data;
using Core.Economy;
using Core.GamePlay;
using LSFramework.Ads;
using UnityEngine;
using UnityEngine.UI;

public sealed partial class AntPlacementPlayback
{
    /// <summary>核对主线合入后的爬塔周期、活动页进退和循环数据关边界.</summary>
    /// <returns>关闭活动页并确认未额外触发广告的任务.</returns>
    private static async Awaitable VerifyActivity()
    {
        var before = PlaybackPlatform.Shows;
        var remaining = TreetopService.GetRemaining();
        Require(TreetopService.Progress == 0 && remaining.TotalHours > 47 && remaining.TotalHours <= 48,
            "三日活动重置或剩余时间不符");
        // 从大厅顶栏实际绑定的活动入口点击. 图标、按钮或监听器漏配时, 直接调用 Show 会掩盖问题.
        var entrance = Read<HomeActivityIcon>(UiHub.Get<HomeView>(), "treetopIcon");
        Require(entrance != null && entrance.name == "TreetopIcon", "大厅缺少爬塔入口");
        var image = entrance.GetComponent<Image>();
        Require(image != null && image.isActiveAndEnabled && image.sprite != null && image.raycastTarget,
            "爬塔图标未绑定图片或无法接收点击");
        await Capture("TreetopEntrance");
        Click(entrance.GetComponent<Button>());
        await Until(UiHub.IsShown<TreetopView>, "从首页图标打开爬塔活动");
        var activity = UiHub.Get<TreetopView>();
        await Wait(0.8f);
        await Capture("Treetop");
        Require(activity.IsShown && activity.NodeCount > 0 && activity.TreeCount > 0, "爬塔面板未完成构建");
        Click(Read<Button>(activity, "_closeButton"));
        await Until(() => !activity.IsShown, "关闭爬塔活动");
        Require(PlaybackPlatform.Shows == before && LevelProgress.ResolveDataLevel(800) == 800 &&
            LevelProgress.ResolveDataLevel(801) == 81 && LevelProgress.ResolveDataLevel(1520) == 800 &&
            LevelProgress.ResolveDataLevel(1521) == 81, "主线数据关循环范围错误");
        Debug.Log($"ANT_PLAY activity PASS entrance={image.sprite.name}, 3-day cycle and level loop");
    }

    /// <summary>通过游戏的关卡加载入口创建实际场景, 每次使用一个新对局.</summary>
    /// <param name="number">主线关卡编号.</param>
    /// <returns>入场动画结束且操作可用后的任务.</returns>
    private static async Awaitable Enter(int number)
    {
        _step = "进入关卡 " + number;
        Debug.Log("ANT_PLAY " + _step);
        await GameSession.LoadAsync(number);
        await WaitForLevel();
        Require(GameSession.CurrentLevel == number && !GameSession.IsDailyChallenge, "实际关号不符 " + number);
    }

    /// <summary>等待真实关卡加载、转场遮罩和 HUD 入场动画全部收尾.</summary>
    /// <returns>已经可交互的主线或每日关卡.</returns>
    private static async Awaitable WaitForLevel()
    {
        await Until(() => !GameSession.IsBusy && GameSession.IsPlaying && Level.Active != null &&
            !Level.Active.IsIntroPlaying && !SceneTransitionOverlay.IsPlaying && UiHub.IsShown<InGameHud>() &&
            !Read<bool>(UiHub.Get<InGameHud>(), "_enterChromeAnimating"), "等待关卡和 HUD 完成入场", 30);
        await Wait(0.5f);
    }

    /// <summary>通过关卡真实的失败路径生成 LoseView 或首局免费复活面板.</summary>
    /// <typeparam name="T">预期打开的页面.</typeparam>
    /// <returns>已进入可点击状态的失败界面.</returns>
    private static async Awaitable<T> Fail<T>() where T : BaseView
    {
        Level.Active.ForceFail();
        await Until(() => UiHub.IsShown<T>(), "等待失败页 " + typeof(T).Name);
        var view = UiHub.Get<T>();
        await Wait(1.8f);
        await Until(() => !Read<bool>(view, "_busy"), "失败页入场");
        return view;
    }

    /// <summary>经真实通关路径打开结算面板, 等待金币和领奖按钮显示.</summary>
    /// <returns>已结束入场动画的结算页.</returns>
    private static async Awaitable<SettlementView> Win()
    {
        Level.Active.ForceWin();
        await Until(() => UiHub.IsShown<SettlementView>(), "打开胜利结算");
        var view = UiHub.Get<SettlementView>();
        await Wait(2.6f);
        await Until(() => !Read<bool>(view, "_rewardLockedByRateus"), "奖励按钮解锁");
        return view;
    }

    /// <summary>验证国家、AB 组别、钱包三者变化后 Banner 可见性和道具栏均能恢复.</summary>
    /// <param name="hud">当前已完成入场的 HUD 实例.</param>
    /// <returns>恢复默认配置后的任务.</returns>
    private static async Awaitable VerifyBanner(InGameHud hud)
    {
        var bar = Read<RectTransform>(hud, "boosterBarRect");
        // 用 visible 表示预期可见性, 等待平台显隐与 HUD 动画都到达该状态.
        async Awaitable Check(bool visible)
        {
            var offset = Read<float>(hud, visible ? "boosterBarBottomOffsetWithBanner" : "boosterBarBottomOffsetNoBanner");
            await Until(() => PlaybackPlatform.BannerVisible == visible && AdsManager.IsBannerShowing == visible &&
                Mathf.Abs(bar.anchoredPosition.y - offset) < 0.5f, "Banner 显隐及 HUD 偏移 " + visible);
            Require(PlaybackPlatform.BannerCreates == 1, "显隐变化导致 Banner 重建");
        }

        // 先切换 no_banner 分组及豁免国家, 再验证临时钱包权益撤销后可恢复.
        await Check(true);
        await Capture("HudRaised");
        AbTestConfig.ApplyRemoteValues(13, "yes", bannerGroup: AbTestConfig.NoBannerGroup);
        AbTestConfig.SetBannerCountryCode("CA");
        await Check(false);
        await Capture("HudLowered");
        AbTestConfig.SetBannerCountryCode("US");
        await Check(true);
        WalletService.Instance.Set(CurrencyType.NoAds, 1);
        await Check(false);
        WalletService.Instance.Set(CurrencyType.NoAds, 0);
        await Check(true);
        AbTestConfig.ApplyRemoteValues(13, "yes");
        Debug.Log("ANT_PLAY banner PASS live country, group, wallet and layout");
    }

    /// <summary>从真实按钮触发插屏提示, 在平台接收时检查帧时长、遮罩和关卡标识.</summary>
    /// <param name="button">当前页面的实际操作按钮.</param>
    /// <param name="placement">预期版位.</param>
    /// <param name="win">是否需验证胜利页的预合叶效果.</param>
    /// <param name="fail">是否模拟平台展示失败.</param>
    /// <returns>唯一关闭回调已经交付时完成的任务.</returns>
    private static async Awaitable Interstitial(Button button, string placement, bool win, bool fail = false)
    {
        AllowInterstitial();
        await Until(AdsManager.IsInterstitialReady, "等待插屏 " + placement);
        var shows = PlaybackPlatform.Shows;
        await Capture(placement + "-" + button.name);
        Click(button);
        if (UiHub.IsShown<RetryView>() || RetryView.ShouldShowRetention(GameSession.CurrentLevel) && !win &&
            !UiHub.IsShown<FreeReviveView>() && !AntAdsService.Current.IsPresenting)
        {
            await Until(() => UiHub.IsShown<RetryView>(), "重开挽留页");
            await Wait(0.5f);
            Click(UiHub.Get<RetryView>().transform.Find("Contnet/BtnRetry").GetComponent<Button>());
        }
        await Until(() => UiHub.IsShown<ADSTimeView>(), "插屏提示 " + placement);
        var began = Time.realtimeSinceStartup;
        Require(AntAdsService.Current.IsPresenting && !AdsManager.IsFullScreenBusy && PlaybackPlatform.Shows == shows,
            "提示阶段提前提交了插屏");
        if (win)
            Require(SceneTransitionOverlay.HasHeldCover && SceneTransitionOverlay.IsPlaying, "结算提示底下没有合叶");
        await Capture(placement + "-prompt");

        // 提示结束后必须把同一笔机会提交到 SDK. 重复关闭和失败后的迟到关闭不能让页面跳转两次.
        await Until(() => PlaybackPlatform.Pending != null, "平台接收插屏 " + placement);
        Require(Time.realtimeSinceStartup - began >= 0.62f && !UiHub.IsShown<ADSTimeView>() &&
            AdsManager.IsFullScreenBusy && PlaybackPlatform.Shows == shows + 1, "实际提示时间或展示占用不符");
        var session = PlaybackPlatform.Take();
        Require(session.Format == AdFormat.INTER && session.Placement == placement, "插屏版位不符");
        CheckContext(placement, true);
        if (fail)
            session.OnAdDisplayFailed(78, "模拟插屏失败");
        else
        {
            Confirm(session, null);
            session.OnAdClosed();
        }
        session.OnAdClosed();
        Require(!Busy(), "结束后仍占用展示权");
    }

    /// <summary>消耗一块真实食物建立关卡进度, 让重开按钮经过游戏的插屏条件.</summary>
    private static void MakeProgress()
    {
        var level = Level.Active;
        if (level.ProgressPercent <= 0.01f)
            level.FoodContainer.Tiles.First(tile => tile != null && tile.ColorIndex >= 0).WithState(FoodTileState.Consumed);
        Require(level.ProgressPercent > 0.01f, "关卡进度未达到重开条件");
    }

    /// <summary>核对重开的唯一开局事件及动画后新局标识.</summary>
    /// <param name="unit">重开前的对局编号.</param>
    /// <param name="method">主动或失败重开的点位值.</param>
    /// <param name="count">点击前的累计开局次数.</param>
    /// <returns>重载和界面恢复均完成时结束.</returns>
    private static async Awaitable Reloaded(string unit, string method, int count)
    {
        await Until(() => LevelRunAnalytics.NearlyUnitId != unit, "重开建立新局 " + method);
        await WaitForLevel();
        var message = PlaybackPlatform.Events.Last(x => x.Name == "level_start").Fields;
        Require(Count("level_start") == count + 1 && (string)message["method"] == method &&
            !UiHub.IsShown<PauseView>() && !UiHub.IsShown<LoseView>() && !UiHub.IsShown<FreeReviveView>() &&
            LevelRunAnalytics.ReviveTimes == 0, "重开次数、来源或恢复状态错误");
    }

    /// <summary>通过暂停页、常规失败页及第十关免费复活页的真实重开按钮执行三条跳转路径.</summary>
    /// <returns>三次重载后均进入新局.</returns>
    private static async Awaitable VerifyRetries()
    {
        // 先模拟上一关留下未到存档点的进度. 通过挽留页确认后再进入主动重开, 进度按新活动规则归零.
        Require(TreetopService.TryProgressOnMainWin(41) && TreetopService.HasProgressAtRisk(), "未建立爬塔挽留场景");
        MakeProgress();
        var unit = LevelRunAnalytics.NearlyUnitId;
        var starts = Count("level_start");
        Click(Read<Button>(UiHub.Get<InGameHud>(), "pauseButton"));
        await Until(() => UiHub.IsShown<PauseView>(), "暂停页");
        await Wait(0.5f);
        await Interstitial(Read<Button>(UiHub.Get<PauseView>(), "retryButton"), "Restart_Active", false);
        await Reloaded(unit, LevelRunAnalytics.StartRestartActive, starts);
        Require(TreetopService.IsAtCheckpoint() && !UiHub.IsShown<RetryView>(), "确认重开未退出挽留页或恢复爬塔存档点");
        Pass("PauseView.Retry");

        // 常规失败重开模拟平台拒绝, 仍应继续原来的重开流程.
        MakeProgress();
        unit = LevelRunAnalytics.NearlyUnitId;
        starts = Count("level_start");
        var lose = await Fail<LoseView>();
        await Interstitial(Read<Button>(lose, "_btnRetry"), "Restart_Passive", false, true);
        await Reloaded(unit, LevelRunAnalytics.StartRestartPassive, starts);
        Pass("LoseView.Retry");

        // 单独调整本地实验的起始关以覆盖 L10, 正式默认 L13 下此页面只会跳过插屏.
        AbTestConfig.ApplyRemoteValues(10, "yes", freeReviveFlag: "yes");
        await Enter(10);
        MakeProgress();
        unit = LevelRunAnalytics.NearlyUnitId;
        starts = Count("level_start");
        var free = await Fail<FreeReviveView>();
        await Interstitial(Read<Button>(free, "_btnRetry"), "Restart_Passive", false);
        await Reloaded(unit, LevelRunAnalytics.StartRestartPassive, starts);
        Pass("FreeReviveView.Retry");
        AbTestConfig.ApplyRemoteValues(13, "yes");

        // 首两个槽已空的判负也必须恢复同一局, 否则流程显示 Playing 但关卡仍在失败状态.
        await Enter(42);
        var empty = await Fail<LoseView>();
        var nests = Level.Active.RemainingNestCount;
        Click(Read<Button>(empty, "_btnAD"));
        var revive = PlaybackPlatform.Take();
        Confirm(revive, "revive");
        revive.OnRewardReceived();
        revive.OnAdClosed();
        await Until(() => !empty.IsShown && !Level.Active.IsFailed && GameSession.IsPlaying, "空站台复活");
        Require(Level.Active.RemainingNestCount == nests && LevelPlayTimer.State == LevelPlayTimer.TimerState.Running,
            "空站台复活扣巢或计时未恢复");
        Debug.Log("ANT_PLAY revive PASS occupied and empty stands");
    }

    /// <summary>主线直接领取与双倍领取分别核对已完成关号、奖励差额和最终导航.</summary>
    /// <returns>完成两次主线返回后结束.</returns>
    private static async Awaitable VerifySettlement()
    {
        // 进度 801 使用数据关 81. 通关后进度已经到 802, 广告仍需归属刚完成的 801.
        await Enter(801);
        var panel = await Win();
        Require(!PlaybackPlatform.BannerVisible && Read<int>(panel, "_clearedLevel") == 801 &&
            GameSession.CurrentLevel == 802 && LevelRunAnalytics.NearlyLevelId == "801" && LevelDataLoader.LastLoadSucceeded,
            "循环关的结算、业务关号或 Banner 错误");
        Require(Read<Transform>(panel, "_treetopRoot").gameObject.activeInHierarchy && TreetopService.Progress == 1,
            "爬塔进度或结算展示异常");
        await Interstitial(Read<Button>(panel, "_rewardButton"), "GameWin", true);
        await Until(() => !GameSession.IsBusy && UiHub.IsShown<HomeView>() && !SceneTransitionOverlay.IsPlaying, "领取返回大厅");
        Require(!SceneTransitionOverlay.HasHeldCover && !panel.IsShown, "结算遮挡未撤销");
        Pass("SettlementView.GameWin");

        // 提前关闭保持在本页, 再次点击获奖只补差价. 普通领取与广告领取共用锁.
        await Enter(750);
        panel = await Win();
        var ad = Read<Button>(panel, "_rewardADButton");
        var amount = Read<int>(panel, "_adClaimAmount");
        var coins = WalletService.Instance.Get(CurrencyType.Coins);
        var grants = Count("ls_reward_ad");
        await Capture("DoubleCoin");
        Click(ad);
        Read<Button>(panel, "_rewardButton").onClick.Invoke();
        var cancelled = PlaybackPlatform.Take();
        Require(cancelled.Placement == "Double_Coin" && Read<bool>(panel, "_adPending"), "双倍结算未占用");
        CheckContext("Double_Coin", true);
        Confirm(cancelled, "coin");
        cancelled.OnAdClosed();
        Require(!Read<bool>(panel, "_adPending") && panel.IsShown && WalletService.Instance.Get(CurrencyType.Coins) == coins,
            "提前关闭仍补发金币或错误跳转");
        await Until(AdsManager.IsRewardedReady, "双倍领取补货");
        Click(ad);
        var paid = PlaybackPlatform.Take();
        Confirm(paid, "coin");
        paid.OnRewardReceived();
        paid.OnRewardReceived();
        paid.OnAdClosed();
        await Until(() => !GameSession.IsBusy && UiHub.IsShown<HomeView>() && !panel.IsShown, "双倍领取返回大厅");
        Require(amount > 0 && WalletService.Instance.Get(CurrencyType.Coins) == coins + amount &&
            Count("ls_reward_ad") == grants + 1, "双倍金币差额不符或多次发奖");

        // 另开一局验证展示失败仍返回原目标页, 只保留通关的基础收益.
        await Enter(44);
        panel = await Win();
        var baseline = WalletService.Instance.Get(CurrencyType.Coins);
        Click(Read<Button>(panel, "_rewardADButton"));
        var failed = PlaybackPlatform.Take();
        Require(failed.Placement == "Double_Coin", "双倍失败场景使用的版位不符");
        failed.OnAdDisplayFailed(83, "模拟失败返回");
        failed.OnRewardReceived();
        failed.OnAdClosed();
        await Until(() => !GameSession.IsBusy && UiHub.IsShown<HomeView>() && !panel.IsShown, "双倍失败返回大厅");
        Require(WalletService.Instance.Get(CurrencyType.Coins) == baseline && Count("ls_reward_ad") == grants + 1,
            "展示失败后迟到奖励增加了金币");
        Pass("SettlementView.DoubleCoin");
    }
}
#endif
