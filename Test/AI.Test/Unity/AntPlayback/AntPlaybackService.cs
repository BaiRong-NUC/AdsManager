#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Linq;
using AntGame.Sdk.Ads;
using LongSuo.Log;
using LSFramework.Ads;
using LSFramework.Ads.Platform.Contracts;
using UnityEngine;

public sealed partial class AntPlacementPlayback
{
    /// <summary>按游戏服务的依赖约定控制同一轮时钟和购买状态.</summary>
    private sealed class Scenario
    {
        internal float Now { get; set; } // 当前游戏秒数.
        internal bool Removed { get; set; } // 提示中途取得去广告权益.
    }

    /// <summary>两个平台复用真实 Ant 后端与 SDK, 只调整游戏时钟、平台回调和假梯度价格.</summary>
    /// <returns>两种格式均经历首载、确认展示和再次备货后完成.</returns>
    private static async Awaitable VerifyService()
    {
        _step = "双格式冷启动";
        var scenario = new Scenario();
        var prompt = false;
        var service = new AntAdsService(new AdsManagerBackend(), () => scenario.Now, () => scenario.Removed,
            visible => prompt = visible);
        Require(PlaybackPlatform.Loads.Count == 2 && PlaybackPlatform.Loads.Contains("rv-base") &&
            PlaybackPlatform.Loads.Contains("in-base"), "无末价时应该只加载两份 Base, 实际为 " + string.Join(",", PlaybackPlatform.Loads));
        Require(PlaybackPlatform.BannerCreates == 1 && !service.IsBannerShowing, "Banner 首载必须隐藏且只创建一次");

        // 关闭后下一帧补奖. 补奖窗口内另外两次请求必须被拦截并各自收尾, 原会话保持占用.
        var rewards = 0;
        var failures = 0;
        var dismissed = 0;
        var closes = 0;
        // 共用同一版位和三种独立终态计数, 检查跨格式拦截.
        void RequestReward() => service.ShowRewarded("PlaybackReward", MsgLogger.RewardType.Coin,
            () => rewards++, () => failures++, () => dismissed++, false);
        RequestReward();
        var first = PlaybackPlatform.Take();
        Require(first.AdUnitId == "rv-base", "激励首轮没有使用 Base");
        first.OnDisplayed();
        Require(first.TryBeginRewardWait(), "隐藏时未进入单帧补奖窗口");
        RequestReward();
        Require(!service.ShowInterstitial("PlaybackBusy", () => closes++).MoveNext() && closes == 1 &&
            failures == 1 && rewards == 0 && service.IsPresenting && AdsManager.IsFullScreenBusy, "补奖期间丢失互斥");
        service.SetBannerVisible(true);
        service.SetBannerVisible(true);
        Require(service.IsBannerShowing && PlaybackPlatform.BannerVisible && service.BannerHeight > 0, "Banner 独立显示失败");
        service.SetBannerVisible(false);
        await Awaitable.NextFrameAsync();

        // 预测恰好等于分界. 激励高档只失败一次, 必须按同一轮退到相邻低档.
        PlaybackPlatform.Price = 10;
        PlaybackPlatform.FailNextUnit = "rv-high";
        first.OnRewardReceived();
        first.OnRewardReceived();
        first.OnAdClosed();
        first.OnAdClosed();
        Require(rewards == 1 && failures == 1 && !service.IsPresenting && !AdsManager.IsFullScreenBusy,
            "补奖或重复关闭导致重复发奖");
        await Until(() => PlaybackPlatform.Loads.Contains("rv-low") && AdsManager.IsRewardedReady(), "激励高档失败退至低档");
        await Awaitable.NextFrameAsync();
        RequestReward();
        var lower = PlaybackPlatform.Take();
        Require(lower.AdUnitId == "rv-low", "激励高档失败后没有选择相邻低档");
        lower.OnDisplayed();
        lower.OnAdClosed();
        Require(dismissed == 1 && rewards == 1, "提前关闭产生奖励");

        // 119 秒拦截, 120 秒允许提示. 提示期间激励不得抢占, 购买去广告后撤销本次展示.
        scenario.Now = 119;
        Require(!service.ShowInterstitial("PlaybackInterval", () => closes++).MoveNext() && closes == 2,
            "未到冷却边界便提交插屏");
        scenario.Now = 120;
        var interrupted = service.ShowInterstitial("PlaybackRemove", () => closes++);
        Require(interrupted.MoveNext() && prompt && interrupted.Current is WaitForSecondsRealtime, "未出现插屏提示");
        RequestReward();
        scenario.Removed = true;
        Require(!interrupted.MoveNext() && !prompt && !service.IsPresenting && failures == 2 && closes == 3 &&
            PlaybackPlatform.Pending == null, "提示期间购买未撤销展示或忙碌请求收尾错误");
        service.SetBannerVisible(true);
        Require(!PlaybackPlatform.BannerVisible, "去广告后仍显示 Banner");
        scenario.Removed = false;

        // 第一轮插屏使用 Base. 关闭后价格恰好等于分界, 下一轮必须实际提交高档单元.
        var inter = service.ShowInterstitial("PlaybackBase", () => closes++);
        Require(inter.MoveNext() && !inter.MoveNext(), "插屏提示未收尾");
        var baseline = PlaybackPlatform.Take();
        Require(baseline.AdUnitId == "in-base", "插屏首轮单元错误");
        baseline.OnDisplayed();
        baseline.OnAdClosed();
        await Until(() => PlaybackPlatform.Loads.Contains("in-high") && AdsManager.IsInterstitialReady(), "插屏分界备货");
        await Awaitable.NextFrameAsync();
        scenario.Now += 120;
        inter = service.ShowInterstitial("PlaybackHigh", () => closes++);
        Require(inter.MoveNext() && !inter.MoveNext(), "高档插屏提示异常");
        var high = PlaybackPlatform.Take();
        Require(high.AdUnitId == "in-high", "等分界时没有展示高档插屏");
        high.OnAdDisplayFailed(123, "本地模拟展示失败");
        high.OnAdClosed();
        Require(closes == 5 && !service.IsPresenting && !AdsManager.IsFullScreenBusy, "插屏展示失败未唯一收尾");
        await Until(() => AdsManager.IsInterstitialReady() && AdsManager.IsRewardedReady(), "双格式补货");
        Debug.Log("ANT_PLAY service PASS Base, tier boundary, fallback, late reward, cooldown, purchase and Banner");
    }

    /// <summary>将独立页面场景置于已过冷却的时点, 实际 119/120 秒行为由服务场景验证.</summary>
    private static void AllowInterstitial()
    {
        var field = typeof(AntAdsService).GetField("_lastFullScreen", Members)
            ?? throw new MissingFieldException(nameof(AntAdsService), "_lastFullScreen");
        field.SetValue(AntAdsService.Current, null);
    }

    /// <summary>通过与原生回调相同的会话完成展示, 按实际加载标识核对版位、收益和奖励用途.</summary>
    /// <param name="session">模拟平台收到的当前库存.</param>
    /// <param name="reward">激励用途, 插屏传空.</param>
    private static void Confirm(IAdPresentation session, string reward)
    {
        // 先确认展示再两次通知同笔收益, 默认映射和补充出口共用一次收入.
        var count = Count("ad_impression");
        session.OnDisplayed();
        session.OnRevenuePaid(0.006, "Local", "exact");
        session.OnRevenuePaid(0.006, "Local", "exact");
        var row = PlaybackPlatform.Events.Last(entry => entry.Name == "ad_impression").Fields;
        Require(Count("ad_impression") == count + 1 && (string)row["placement"] == session.Placement &&
            (string)row["ad_unit_name"] == session.AdUnitId && row.ContainsKey("ad_unique_id"), "已归属收益不唯一或关联错误");
        row.TryGetValue("reward_type", out var type);
        Require((string)type == reward, $"激励用途不匹配 {session.Placement} actual={type}, expected={reward}");
    }

    /// <summary>同一按钮依次回放展示失败、提前关闭、重复奖励, 确保非获奖分支能再次点击.</summary>
    /// <param name="tap">实际预制体按钮或关卡中可点击的扩展槽入口.</param>
    /// <param name="locked">当前页面对该次操作的占用状态.</param>
    /// <param name="placement">本次应提交的真实版位.</param>
    /// <param name="reward">对应的广告用途.</param>
    /// <param name="inGame">当前是否属于有效对局.</param>
    /// <param name="checkFailure">未获奖时核对原始游戏余额或资格的操作.</param>
    /// <param name="during">广告占用时额外投递关闭、重复点击等操作.</param>
    /// <returns>获奖后回调与下一轮备货均完成的任务.</returns>
    private static async Awaitable VerifyReward(Action tap, Func<bool> locked, string placement,
        string reward, bool inGame, Action checkFailure, Action during = null)
    {
        var previous = Count("ls_reward_ad");
        await Capture(placement + "-" + reward);
        foreach (var result in new[] { "failed", "dismissed", "rewarded" })
        {
            await Until(() => !Busy() && AdsManager.IsRewardedReady() && !locked(), placement + " " + result);
            var original = PlaybackPlatform.Shows;
            tap();
            during?.Invoke();
            Require(locked() && Busy() && PlaybackPlatform.Shows == original + 1, "点击后没有进入展示状态 " + placement);
            var session = PlaybackPlatform.Take();
            Require(session.Placement == placement && session.Format == AdFormat.REWARDED, "实际激励版位错误");
            CheckContext(placement, inGame);
            if (result == "failed")
                session.OnAdDisplayFailed(77, "模拟失败");
            else
            {
                Confirm(session, reward);
                if (result == "rewarded")
                {
                    session.OnRewardReceived();
                    session.OnRewardReceived();
                }
                session.OnAdClosed();
            }
            session.OnAdClosed();
            session.OnRewardReceived();
            await Until(() => !Busy() && AdsManager.IsRewardedReady(), placement + " 终态");
            if (result != "rewarded")
            {
                Require(!locked() && Count("ls_reward_ad") == previous, "非成功分支发奖或按钮仍锁定");
                checkFailure();
                // 设备截图等待上一条模拟失败提示自然退场, 避免遮挡下一版位的实际控件.
                if (!Application.isEditor && result == "failed")
                    await Wait(1.8f);
            }
        }
        Require(Count("ls_reward_ad") == previous + 1, "页面奖励没有唯一交付 " + placement);
    }

    /// <summary>在同一轮实际页面回放中逐笔核对七个点位、激励用途与阈值上报, 所有接收器只写内存.</summary>
    private static void VerifyReceipts()
    {
        var rows = PlaybackPlatform.Events;
        // 同时验证双向覆盖与键的唯一性, 防止相同的总数掩盖一笔漏报和一笔重报.
        var decisions = Keys("ls_ad_decision", "decision_id");
        var loads = Keys("ls_ad_request", "ad_unique_id");
        Require(decisions.SetEquals(Keys("ls_ad_snapshot", "decision_id")), "决策与快照无法按完整 ID 配对");
        Require(loads.SetEquals(Keys("ls_ad_load", "ad_unique_id")) && loads.Count == PlaybackPlatform.Loads.Count,
            "请求和加载结果与平台发单不符");
        var statuses = rows.Where(item => item.Name == "ls_ad_opportunity").Select(item => item.Fields).ToArray();
        Require(statuses.Length > 0 && statuses.All(fields => !fields.TryGetValue("ad_unique_id", out var id) ||
            loads.Contains((string)id)) && Count("ls_fail_display") > 0, "展示或失败详情未正确关联");

        // 标准实收逐笔到达, Banner 收入独立于全屏库存. 仅派生的总额事件按 0.01 美元累计.
        var impressions = rows.Where(item => item.Name == "ad_impression").Select(item => item.Fields).ToArray();
        var seen = new HashSet<string>();
        var expected = new List<double>();
        var balance = 0d;
        foreach (var fields in impressions)
        {
            if ((string)fields["ad_format"] == "BANNER")
                Require(!fields.ContainsKey("ad_unique_id") && !fields.ContainsKey("show_id"), "Banner 串入全屏收益");
            else
                Require(loads.Contains((string)fields["ad_unique_id"]) && seen.Add((string)fields["show_id"]),
                    "同一全屏重复计收或库存缺失");
            balance += (double)fields["value"];
            if (balance >= 0.01d)
            {
                expected.Add(balance);
                balance = 0;
            }
        }
        var taichi = rows.Where(item => item.Name == "Ad_Impression_Revenue").Select(item => (double)item.Fields["value"]);
        var totals = rows.Where(item => item.Name == "Total_Ads_Revenue_001").Select(item => (double)item.Fields["value"]);
        Require(impressions.Length > seen.Count && seen.Count > 0 && expected.Count > 0 && expected.SequenceEqual(totals),
            "Banner、全屏或收入阈值事件缺失");
        Require(PlaybackPlatform.Attributed.SequenceEqual(taichi) &&
            PlaybackPlatform.Attributed.SequenceEqual(impressions.Select(item => (double)item["value"])),
            "Adjust、Taichi 和标准收益金额或顺序不一致");
        Debug.Log($"ANT_PLAY receipts PASS decisions={decisions.Count} loads={loads.Count} opportunities={statuses.Length} " +
            $"failures={Count("ls_fail_display")} full={seen.Count} banner={impressions.Length - seen.Count} totals={expected.Count}");
    }

    /// <summary>核对某点位的完整关联键集合, 缺键或重复均应中断回放.</summary>
    /// <param name="name">待校验的点位名.</param>
    /// <param name="key">应该唯一的关联字段.</param>
    /// <returns>本轮已观察到的非空唯一标识.</returns>
    private static HashSet<string> Keys(string name, string key)
    {
        var result = new HashSet<string>();
        foreach (var row in PlaybackPlatform.Events.Where(item => item.Name == name))
        {
            var id = (string)row.Fields[key];
            Require(!string.IsNullOrEmpty(id) && result.Add(id), "缺失或重复关联键 " + name);
        }
        Require(result.Count > 0, "未收到点位 " + name);
        return result;
    }
}
#endif
