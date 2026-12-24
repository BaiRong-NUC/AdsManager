#if UNITY_5_3_OR_NEWER
using System.Linq;
using AntGame;
using AntGame.UI;
using Core.Economy;
using GameKit.Framework;
using LSFramework.Ads;
using UnityEngine;
using UnityEngine.UI;

public sealed partial class AntPlacementPlayback
{
    /// <summary>在暂停和失败的交接动画结束后, 操作真正的扣命确认按钮.</summary>
    /// <param name="confirm">为真时继续离开当前局, 否则取消并返回原页.</param>
    /// <returns>对应按键已经触发的任务.</returns>
    private static async Awaitable RespondToLifeLoss(bool confirm)
    {
        await Until(UiHub.IsShown<LifeLoseView>, "等待扣命确认");
        await Wait(0.5f);
        var node = UiHub.Get<LifeLoseView>().transform.Find("Content/AnimNode");
        Click(node.Find(confirm ? "BtnRetry" : "CloseBtn").GetComponent<Button>());
    }

    /// <summary>用最后一条生命触发失败重开, 核对先回厅再补命的展示归属和余额.</summary>
    /// <returns>离开失败局且补命结束后完成.</returns>
    private static async Awaitable VerifyEmptyRetry()
    {
        // 已有真实关卡进度且插屏冷却结束, 确保仅因无命而跳过本次插屏.
        WalletService.Instance.Set(CurrencyType.Lives, 1);
        AllowInterstitial();
        MakeProgress();
        var shows = PlaybackPlatform.Shows;
        var lose = await Fail<LoseView>();
        Click(Read<Button>(lose, "_btnRetry"));
        await RespondToLifeLoss(true);
        await Until(() => !GameSession.IsBusy && UiHub.IsShown<HomeView>() && UiHub.IsShown<LifeView>() &&
            !SceneTransitionOverlay.IsPlaying, "生命耗尽后回厅补给");
        Require(!LifeService.CanPlay && PlaybackPlatform.Shows == shows && !Busy(), "生命耗尽仍重开或播放插屏");

        // 大厅补命提交时没有上一局标识, 回调只解除当前弹窗的占用. 未回满仍可手动关闭.
        var panel = UiHub.Get<LifeView>();
        Click(Read<Button>(panel, "adButton"));
        CheckContext("Life", false);
        var ad = PlaybackPlatform.Take();
        Confirm(ad, "life");
        ad.OnRewardReceived();
        ad.OnAdClosed();
        Require(LifeService.Lives == 1 && panel.IsShown, "耗尽后补命未到账或提前关页");
        Click(Read<Button>(panel, "closeButton"));
        await Until(() => !panel.IsShown && !Busy(), "补命后手动关闭");
        Debug.Log("ANT_PLAY life PASS empty retry and lobby context");
    }

    /// <summary>从首页生命栏进入补充页, 核对自然恢复、激励和金币三条路径的互斥及实际到账量.</summary>
    /// <returns>生命补满、面板关闭且游戏恢复后完成.</returns>
    private static async Awaitable VerifyLife()
    {
        // 旧存档中有 900 秒无限生命. 有效期内即使失败也不扣命, 过期后满命玩家仍不能重复补充.
        _step = "首页生命栏";
        var home = UiHub.Get<HomeView>();
        var bar = Read<Button>(home, "_lifeBarButton");
        var lifeIcon = Read<GameObject>(home, "_lifeIcon");
        var infinite = Read<GameObject>(home, "_lifeInfinite");
        Require(lifeIcon.activeInHierarchy && infinite.activeInHierarchy, "无限生命状态丢失生命底图或无限标志");
        var wallet = WalletService.Instance;
        LifeTime += 899;
        LifeService.ConsumeOnFail();
        Click(bar);
        Require(LifeService.InfiniteSeconds == 1 && LifeService.IsFull && !UiHub.IsShown<LifeView>(),
            "无限生命期间错误扣命或打开补给页");
        Game.Save.Flush();
        Require(PlayerPrefs.GetString("wallet_102") == "1" &&
            int.TryParse(PlayerPrefs.GetString("life_infinite_tick_unix"), out var lastTick) && lastTick == LifeTime,
            "无限生命剩余时长与计时基准未在同一次存档更新");
        LifeTime++;
        LifeService.Tick();
        await Until(() => lifeIcon.activeInHierarchy && !infinite.activeInHierarchy, "恢复普通生命图标");
        Click(bar);
        Require(!LifeService.IsInfinite && !UiHub.IsShown<LifeView>(), "满命仍可补给或无限生命未按秒到期");
        LifeTime += LifeService.RegenSeconds;
        LifeService.Tick();
        Require(Game.Save.GetInt("life_infinite_tick_unix", -1) == 0, "无无限生命时仍在持续写入计时基准");

        // 预留两格缺口. 失败、提前关闭均不入账, 成功后只增加一条, 未满时保持原页和原恢复时刻.
        LifeService.ConsumeOnFail();
        LifeService.ConsumeOnFail();
        Click(bar);
        await Until(UiHub.IsShown<LifeView>, "打开生命补给页");
        await Wait(0.5f);
        var panel = UiHub.Get<LifeView>();
        var ad = Read<Button>(panel, "adButton");
        var coin = Read<Button>(panel, "coinButton");
        wallet.Set(CurrencyType.Coins, LifeService.CoinRefillCost);
        await VerifyReward(() => Click(ad), () => Read<bool>(panel, "_busy"), "Life", "life", false,
            () => Require(panel.IsShown && LifeService.Lives == 3, "未获奖却补命或关窗"), () =>
            {
                // 即使监听器再次收到点击, 也不能重复请求、扣款或提早退出.
                ad.onClick.Invoke();
                coin.onClick.Invoke();
                Read<Button>(panel, "closeButton").onClick.Invoke();
                Require(panel.IsShown && wallet.Get(CurrencyType.Coins) == LifeService.CoinRefillCost, "补给期间误关或扣款");
            });
        var reward = PlaybackPlatform.Events.Last(row => row.Name == "ls_reward_ad").Fields;
        Require(panel.IsShown && LifeService.Lives == 4 && (string)reward["type"] == "life" &&
            reward["num"].ToString() == "1", "补给广告未按实际收到的生命记账");

        // 顶栏与正文各有一个倒计时. 从 3 条补到 4 条后同时检查两个位置, 不能让预制体占位值掩盖失败.
        var top = panel.transform.Find("Content/TopBar/LifeBar");
        var amount = top.Find("LifeNum").GetComponent<TMPro.TMP_Text>();
        var timer = top.Find("TimeTxt").GetComponent<TMPro.TMP_Text>();
        Require(amount.text == "4" && Read<TMPro.TMP_Text>(panel, "healthText").text == amount.text,
            "补命后顶栏与正文生命数不一致, 顶栏=" + amount.text);
        LifeTime += 3;
        await Wait(0.1f);
        Require(timer.text == LifeService.FormatHomeTime() && Read<TMPro.TMP_Text>(panel, "timeText").text == timer.text,
            "补给页两个倒计时未随自然恢复同步");
        Require(CoinBarAlert.FindCoinBar(panel.transform) != null &&
            Read<TMPro.TMP_Text>(panel, "coinText").text == wallet.Get(CurrencyType.Coins).ToString("N0"),
            "补给页金币余额或余额不足提示目标丢失");

        // 模拟礼包在停留期间到账, 顶栏临时切换到无限生命. 期间点击不能消耗金币或提交更多广告.
        var infiniteSign = top.Find("Infinite").gameObject;
        var beforeGrant = PlaybackPlatform.Shows;
        wallet.Add(CurrencyType.InfiniteLife, 60);
        await Until(() => infiniteSign.activeInHierarchy && !amount.gameObject.activeSelf, "补给页显示无限生命");
        ad.onClick.Invoke();
        coin.onClick.Invoke();
        Require(timer.text == LifeService.FormatClock(60) && PlaybackPlatform.Shows == beforeGrant &&
            wallet.Get(CurrencyType.Coins) == LifeService.CoinRefillCost, "无限生命标志、倒计时或补给限制失效");
        LifeTime += 60;
        await Until(() => !infiniteSign.activeSelf && amount.gameObject.activeInHierarchy && amount.text == "4",
            "补给页恢复普通生命");

        // 第二条广告播放时自然回满. 到达的成功回调只关闭页面, 不得多算一条广告奖励.
        var count = Count("ls_reward_ad");
        Click(ad);
        var session = PlaybackPlatform.Take();
        LifeTime += LifeService.RegenSeconds;
        Confirm(session, "life");
        session.OnRewardReceived();
        session.OnAdClosed();
        await Until(() => !panel.IsShown && AdsManager.IsRewardedReady(), "观看时自然回满");
        Require(LifeService.IsFull && Count("ls_reward_ad") == count, "自然回满被重复计入广告奖励");

        // 金币不足时允许留在补给页重试. 金额恰好够时按购买价格扣一次并回满, 不应调用广告.
        var shows = PlaybackPlatform.Shows;
        LifeService.ConsumeOnFail();
        wallet.Set(CurrencyType.Coins, LifeService.CoinRefillCost - 1);
        Click(bar);
        await Wait(0.5f);
        Click(coin);
        Require(panel.IsShown && LifeService.Lives == 4 && wallet.Get(CurrencyType.Coins) == LifeService.CoinRefillCost - 1,
            "余额不足仍消费或发放生命");
        wallet.Add(CurrencyType.Coins, 1);
        Click(coin);
        await Until(() => !panel.IsShown, "金币回满自动关闭");
        Require(LifeService.IsFull && wallet.Get(CurrencyType.Coins) == 0 && PlaybackPlatform.Shows == shows,
            "金币补充生命的到账量或扣款错误");
        Pass("LifeView.Ad");
    }
}
#endif
