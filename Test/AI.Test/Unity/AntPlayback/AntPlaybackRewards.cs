#if UNITY_5_3_OR_NEWER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AntGame;
using AntGame.DailyChallenge;
using AntGame.Sdk.LiveOps;
using AntGame.UI;
using Core.Economy;
using Core.GamePlay;
using LSFramework.Ads;
using UnityEngine;
using UnityEngine.UI;

public sealed partial class AntPlacementPlayback
{
    /// <summary>点击顶部及四个连续奖励, 再从日历解锁历史关卡, 完成每日关并返回此前的日历.</summary>
    /// <returns>每日关结算和主页恢复结束后的任务.</returns>
    private static async Awaitable VerifyDaily()
    {
        // 新版首页把奖励入口移到了去广告入口旁. 经由实际按钮确认移动后仍到达每日奖励页.
        var entrance = Read<HomeActivityIcon>(UiHub.Get<HomeView>(), "dailyRewardIcon");
        Click(entrance.GetComponent<Button>());
        await Until(UiHub.IsShown<DailyRewardView>, "首页打开每日奖励");
        var rewards = UiHub.Get<DailyRewardView>();
        await Wait(0.6f);
        var top = Read<Button>(Read<object>(rewards, "_free"), "UnlockButton");
        var wallet = WalletService.Instance;
        var coins = wallet.Get(CurrencyType.Coins);
        Click(top);
        Require(wallet.Get(CurrencyType.Coins) == coins + Read<DailyRewardView.RewardSpec>(rewards, "freeReward").coinAmount &&
            DailyRewardService.CanClaimTopAd(), "首次免费奖励没有切换到广告领取");
        await Wait(0.5f);

        // 冷却中的第二轮顶部奖励按预制体分钟数换成秒, 每次失败后仍可在本页重试.
        var before = FastSpeedService.RemainingSeconds;
        var seconds = Read<DailyRewardView.RewardSpec>(rewards, "freeSpeedReward").fastSpeedMinutes * 60;
        await VerifyReward(() => Click(top), () => Read<bool>(rewards, "_busy"), "Daily_Rewards_top_ad", "speed", false,
            () => Require(DailyRewardService.CanClaimTopAd() && FastSpeedService.RemainingSeconds == before,
                "顶部广告提前解锁或给予加速"), () =>
            {
                Read<Button>(rewards, "closeButton").onClick.Invoke();
                top.onClick.Invoke();
                Require(rewards.IsShown, "广告期间关闭了每日奖励");
            });
        Require(DailyRewardService.IsTopCompleted && FastSpeedService.RemainingSeconds == before + seconds,
            "顶部奖励未准确发放");
        Pass("DailyRewardView.Top");

        // 逐格使用真实配置, 校验发奖数额、下一格解锁、已领按钮禁用和进度动画.
        var slots = Read<IList>(rewards, "_ads");
        var specs = Read<DailyRewardView.RewardSpec[]>(rewards, "adRewards");
        Require(slots.Count == DailyRewardService.AdRewardCount && slots.Count == specs.Length, "每日奖励格数与配置不符");
        for (var i = 0; i < slots.Count; i++)
        {
            var index = i;
            var button = Read<Button>(slots[index], "UnlockButton");
            var spec = specs[index];
            var type = spec.isFastSpeed ? CurrencyType.FastSpeed : CurrencyType.Coins;
            var amount = spec.isFastSpeed ? spec.fastSpeedMinutes * 60 : spec.coinAmount;
            var initial = wallet.Get(type);
            await VerifyReward(() => Click(button), () => Read<bool>(rewards, "_busy"), "Daily_Rewards_" + index,
                spec.isFastSpeed ? "speed" : "coin", false,
                () => Require(wallet.Get(type) == initial && DailyRewardService.IsAdUnlocked(index), "奖励格提前发奖"));
            await Wait(0.65f);
            Require(wallet.Get(type) == initial + amount && DailyRewardService.ClaimedAdCount == index + 1 &&
                !button.interactable && !DailyRewardService.TryClaimAd(index), "重复领取或进度错误 " + index);
        }
        Require(Mathf.Approximately(DailyRewardService.Progress01, 1f), "四格奖励进度未走满");
        Pass("DailyRewardView.Chain");
        Click(Read<Button>(rewards, "closeButton"));
        await Until(() => !rewards.IsShown, "关闭每日奖励");

        // 选择真实日历中的历史日. 月初需先翻到上个月, 成功回调前不允许进入游戏.
        var calendar = UiHub.Show<DailyChallengeView>();
        await Wait(0.7f);
        var yesterday = DateTime.Today.AddDays(-1);
        if (yesterday.Month != DateTime.Today.Month)
        {
            Click(Read<Button>(calendar, "_prevButton"));
            await Wait(0.5f);
        }
        var item = calendar.GetComponentsInChildren<DailyChallengeDayItem>().Single(day => day.Day == yesterday.Day);
        Click(Read<Button>(item, "button"));
        var play = Read<Button>(calendar, "_playButton");
        Require(DailyChallengeService.NeedsAdToPlay(yesterday.Year, yesterday.Month, yesterday.Day), "历史日应先解锁");
        await VerifyReward(() => Click(play), () => Read<bool>(calendar, "_busy"), "Daily_Challenge_Unlock", "coin", false,
            () => Require(!GameSession.IsDailyChallenge && play.interactable &&
                DailyChallengeService.NeedsAdToPlay(yesterday.Year, yesterday.Month, yesterday.Day), "取消后仍解锁了历史日"),
            () => Read<Button>(calendar, "_closeButton").onClick.Invoke());
        await WaitForLevel();
        Require(GameSession.IsDailyChallenge && GameSession.DailyDay == yesterday.Day &&
            GameSession.DailyMonth == yesterday.Month && LevelRunAnalytics.NearlyFlag == "daily" &&
            LevelRunAnalytics.NearlyLevelId == GameSession.FormatDailyAnalyticsLevelId(yesterday.Month, yesterday.Day),
            "每日解锁没有进入选中日期");
        Pass("DailyChallengeView.Unlock");

        // 经每日挑战的胜利按钮返回日历, 保留关卡快照且每日关不增加主线结算金币.
        await Until(() => PlaybackPlatform.BannerVisible, "每日挑战 Banner");
        var dailyCoins = wallet.Get(CurrencyType.Coins);
        var settlement = await Win();
        await Interstitial(Read<Button>(settlement, "_dailyContinueButton"), "GameWin", true);
        await Until(() => UiHub.IsShown<DailyChallengeView>() && !GameSession.IsBusy && !SceneTransitionOverlay.IsPlaying,
            "返回每日挑战日历");
        Require(!GameSession.IsDailyChallenge && wallet.Get(CurrencyType.Coins) == dailyCoins &&
            !SceneTransitionOverlay.HasHeldCover, "每日结算额外发金币或转场仍遮挡");
        UiHub.Hide<DailyChallengeView>();
    }

    /// <summary>从主线关卡检查加速、道具、额外槽与失败复活, 回调通过实际 SDK 结算.</summary>
    /// <returns>全部奖励、飞入动画与复活后的控件恢复完成时结束.</returns>
    private static async Awaitable VerifyGameplay()
    {
        await Enter(42);
        var hud = UiHub.Get<InGameHud>();
        await VerifyBanner(hud);

        // 剩余时间处于 HUD 的广告入口区间. 成功后显示加速倒计时, 滑出广告入口.
        WalletService.Instance.Set(CurrencyType.FastSpeed, 90);
        hud.ResumeFastSpeed();
        var speedAd = Read<Button>(hud, "adSpeedButton");
        await Until(() => speedAd.isActiveAndEnabled, "HUD 加速入口入场");
        await Wait(0.5f);
        var before = FastSpeedService.RemainingSeconds;
        await VerifyReward(() => Click(speedAd), () => Read<bool>(hud, "_adSpeedBusy"), "AdSpeed", "speed", true,
            () => Require(FastSpeedService.RemainingSeconds <= before, "HUD 提前增加倍速"));
        await Until(() => !speedAd.isActiveAndEnabled, "HUD 加速入口退场");
        Require(FastSpeedService.RemainingSeconds > before + FastSpeedService.AdRefillSeconds - 5 &&
            FastSpeedService.RemainingSeconds <= before + FastSpeedService.AdRefillSeconds, "HUD 倍速发放异常");
        Pass("InGameHud.AdSpeed");

        // 耗尽倍速后再通过弹窗领取, 免费按钮路径单独检查, 防止误发广告.
        FastSpeedService.ClearAll();
        var speed = UiHub.Show<SpeedUpView>();
        await Wait(0.5f);
        var refill = Read<Button>(speed, "adButton");
        await VerifyReward(() => Click(refill), () => Read<bool>(speed, "_busy"), "SpeedUp", "speed", true,
            () => Require(!FastSpeedService.HasRemaining && speed.IsShown, "加速弹窗错误关闭或提前发奖"),
            () => Read<Button>(speed, "closeButton").onClick.Invoke());
        await Until(() => !speed.IsShown, "加速弹窗关闭");
        Require(FastSpeedService.RemainingSeconds >= FastSpeedService.AdRefillSeconds - 2 &&
            FastSpeedService.RemainingSeconds <= FastSpeedService.AdRefillSeconds, "弹窗加速秒数不正确");
        Pass("SpeedUpView.Ad");

        // 首次解锁免费体验后同一按钮应播放领取动画并发放免费时长, 不提交广告.
        var shows = PlaybackPlatform.Shows;
        FastSpeedService.ClearAll();
        FastSpeedService.MarkFreeOfferUnlocked();
        speed = UiHub.Show<SpeedUpView>();
        await Wait(0.5f);
        Click(Read<Button>(speed, "adButton"));
        await Until(() => !speed.IsShown && FastSpeedService.IsFreeOfferClaimed, "免费倍速动画");
        Require(PlaybackPlatform.Shows == shows && FastSpeedService.RemainingSeconds >= FastSpeedService.FreeRefillSeconds - 2,
            "免费加速错误触发了广告或未发放");

        // 四种道具共用 Booster, 要求用途与每个实际入账的道具相符, 到达后解除计数占用.
        foreach (var type in new[] { BoosterType.AddSlot, BoosterType.Shuffle, BoosterType.Balloon, BoosterType.Vacuum })
        {
            var popup = UiHub.Show<AddBoosterView>(type);
            await Wait(0.5f);
            var ad = Read<Button>(popup, "adBtn");
            var count = BoosterInventory.GetCount(type);
            await VerifyReward(() => Click(ad), () => Read<bool>(popup, "_busy"), "Booster",
                LevelRunAnalytics.BoosterTypeKey(type), true,
                () => Require(popup.IsShown && BoosterInventory.GetCount(type) == count, "道具失败分支误发"));
            await Until(() => !popup.IsShown && !Read<bool>(popup, "_busy"), "道具飞入 " + type);
            Require(BoosterInventory.GetCount(type) == count + 1, "道具数量不正确 " + type);
        }
        Pass("AddBoosterView.Ad");

        // 实际挂在炮台上的虚线入口走世界点击路径, 发奖完成后只移除虚线态组件.
        var offer = Read<FreeSlotOffer>(Level.Active, "_abFreeSlotOffer");
        Require(offer != null && offer.RequiresRewardedAd, "高关卡没有激励扩展槽");
        var slots = LevelRunAnalytics.SlotTimes;
        await VerifyReward(offer.OnTapped, () => Read<bool>(offer, "_busy"), "Booster", "extraslot", true,
            () => Require(LevelRunAnalytics.SlotTimes == slots, "扩展槽提前生效"));
        await Until(() => offer == null, "扩展槽替换");
        Require(LevelRunAnalytics.SlotTimes == slots + 1, "扩展槽未唯一计入本局");
        Pass("FreeSlotOffer.Ad");

        // 先用关卡正常上架路径放置一个蚁巢, 确保真实的复活升空动画会执行.
        var fronts = new List<Gun>();
        Level.Active.CollectQueueFrontGuns(fronts, 20);
        var selected = fronts.First(gun => Level.Active.CanSelectGun(gun));
        Require(Level.Active.TryAssignGunToStand(selected), "无法为复活场景放置蚁巢");
        await Until(() => selected.State == GunState.OnBattle, "蚁巢上架");
        var nests = Level.Active.RemainingNestCount;

        // 复活的动画必须在本局结束, 保持原来的 unit_id, 不重建关卡.
        var unit = LevelRunAnalytics.NearlyUnitId;
        var lose = await Fail<LoseView>();
        var revive = Read<Button>(lose, "_btnAD");
        await VerifyReward(() => Click(revive), () => Read<bool>(lose, "_busy"), "Revive", "revive", true,
            () => Require(lose.IsShown && Level.Active.IsFailed && LevelRunAnalytics.ReviveTimes == 0, "非奖励回调复活"));
        await Until(() => !lose.IsShown && !Level.Active.IsFailed && GameSession.IsPlaying, "复活动画和计时恢复");
        Require(LevelRunAnalytics.ReviveTimes == 1 && LevelRunAnalytics.NearlyUnitId == unit && !LevelRunAnalytics.LevelEnded,
            $"复活后对局状态异常 count={LevelRunAnalytics.ReviveTimes}, ended={LevelRunAnalytics.LevelEnded}");
        Require(Level.Active.RemainingNestCount < nests, "站台蚁巢未清除");
        Require(LevelPlayTimer.State == LevelPlayTimer.TimerState.Running,
            $"复活后计时未恢复 timer={LevelPlayTimer.State}, focused={Application.isFocused}, paused={FastSpeedService.IsApplicationPaused}");
        Pass("LoseView.Revive");
    }
}
#endif
