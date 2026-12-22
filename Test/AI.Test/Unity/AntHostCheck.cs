#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using LSFramework.Ads.Contracts;
using AntGame;
using AntGame.Sdk.Ads;
using LongSuo.Log;
using LSFramework.Ads.Flow.Show;
using UnityEngine;

/// <summary>随校验脚本临时编入隔离工程的游戏程序集, 只调用配置工厂和可控后端, 不进入 Play Mode.</summary>
public static partial class AntHostCheck
{
    /// <summary>从编辑器验收入口运行真实游戏展示服务的无网络用例.</summary>
    public static void Execute()
    {
        if (!Application.isBatchMode || Application.isPlaying)
            throw new InvalidOperationException("本检查只允许在验证副本的编辑器批处理模式运行.");

        // 读取游戏实际配置与当前程序集元数据, 不调用 AdsManager.Init 或任何厂商接口.
        var game = typeof(AntAdsService).Assembly;
        var references = game.GetReferencedAssemblies().Select(reference => reference.Name).ToArray();
        Check(references.Contains("AdsManager") && !references.Any(name => name.StartsWith("Firebase.") ||
            name.StartsWith("AdjustSdk.") || name.StartsWith("MaxSdk.")), "游戏仍直接依赖厂商程序集.");
        Check(game.GetType("ApplovinSDKManager") == null && game.GetType("AdjustCallback") == null &&
            game.GetType("AntGame.Sdk.Ads.LegacyMaxBackend") == null, "游戏程序集仍包含旧入口.");
        var config = AntAdConfigSource.Create();
        ValidateConfig(config);
        VerifyModelContext(config);
        VerifyRewards();
        VerifyInterstitial();
        Debug.Log("QA139 Ant config, single SDK, rewards, prompt, cooldown and Banner PASS");
    }

    /// <summary>核对当前构建平台的真实单元形状、分界、独立归因与配置回调.</summary>
    /// <param name="config">由生产工厂创建的配置, 只检查数据.</param>
    private static void ValidateConfig(LSFramework.Ads.AdsConfig config)
    {
        Check(config.RewardedIds.Length == 1 && config.RewardedBoundaries == null && !config.RewardedProbe.Enabled &&
            !string.IsNullOrWhiteSpace(config.Banner.AdUnitId) && config.Banner.Height.Equals(100f), "激励或 Banner 配置错误.");
#if UNITY_ANDROID
        // 与 .NET 的单元回放和训练导出样本逐项对齐, 防止同样数量的 ID 换序或单个分界漂移.
        var expected = new LSFramework.Ads.AdsConfig();
        LSFramework.Ads.Tests.AI.Test.Unity.AntInterstitialFixture.ApplyAndroidInterstitial(expected);
        var bands = config.InterstitialBoundaries;
        Check(config.InterstitialIds.Length == 11 && config.InterstitialIds.Distinct().Count() == 11 &&
            config.InterstitialIds.SequenceEqual(expected.InterstitialIds) &&
            bands.SequenceEqual(expected.InterstitialBoundaries) &&
            config.InterstitialProbe.Enabled && config.InterstitialProbe.ConfirmAscendingFloors("US") &&
            !config.InterstitialProbe.ConfirmAscendingFloors("JP"), "Android 插屏梯度或国家限制错误.");
#elif UNITY_IOS
        Check(config.InterstitialIds.Length == 1 && config.InterstitialBoundaries == null &&
            !config.InterstitialProbe.Enabled, "iOS 必须只配置一个 Base.");
#endif
        // 两个平台复用实验与归因映射, 缺失任一路径都可能让页面表现正常却丢失业务事件.
        var remote = config.Firebase.RemoteConfig;
        Check(remote.Defaults.Count == 8 && remote.Fields.Count == 8 && remote.OnApplied != null &&
            config.Tracking.OnShowEvent != null && config.Attribution.UserPropertyBindings.Count == 7 &&
            !string.IsNullOrWhiteSpace(config.Attribution.ResolveEventToken(AntAdConfigSource.LevelComplete, 10)),
            "实验、归因或原展示回调配置缺失.");
    }

    /// <summary>重复、同步与延迟发奖回放, 检查关卡快照、每日页清空上下文和重入时的暂停状态.</summary>
    private static void VerifyRewards()
    {
        // 第一条使用主线关卡. 未完成期间重复请求必须失败, 原有点击的回调仍然可以正常结束.
        LevelRunAnalytics.ResetForNewRun("12", "run-A", "normal");
        var backend = new RecordingBackend();
        var ads = new AntAdsService(backend, () => 0f, () => false, _ => { });
        var granted = 0;
        var failed = 0;
        var dismissed = 0;
        ads.ShowRewarded("Revive", MsgLogger.RewardType.Revive, () => granted++, () => failed++, () => dismissed++);
        Check(ads.IsPresenting && backend.Context.UnitId == "run-A" && backend.Context.LevelId == "12", "激励未绑定本局.");
        ads.ShowRewarded("Busy", MsgLogger.RewardType.Speed, () => granted++, () => failed++, null);
        Check(failed == 1 && ads.IsPresenting, "重复请求释放了原会话.");
        backend.Finish(AdShowResult.Rewarded);
        Check(granted == 1 && !ads.IsPresenting, "重复结果触发多次发奖.");

        // 每日页面即使还保留上一局统计也应使用空上下文, 主动关闭和失败都不能发奖.
        ads.ShowRewarded("Daily_Challenge_Unlock", MsgLogger.RewardType.Coin,
            () => granted++, () => failed++, () => dismissed++, false);
        Check(backend.Context.UnitId == null && backend.Context.LevelId == null && backend.Context.Flag == null,
            "每日解锁污染了上局上下文.");
        backend.Finish(AdShowResult.Dismissed);
        ads.ShowRewarded("Booster", MsgLogger.RewardType.ExtraSlot, () => granted++, () => failed++, null);
        backend.Finish(AdShowResult.Failed);
        Check(granted == 1 && failed == 2 && dismissed == 1 && !ads.IsPresenting, "激励三态映射或终态清理错误.");

        // 上一条成功回调内立即再次展示, 旧 finally 不能清理新一轮计时状态.
        ads.ShowRewarded("Revive", MsgLogger.RewardType.Revive,
            () => ads.ShowRewarded("SpeedUp", MsgLogger.RewardType.Speed, () => granted++, () => failed++, null),
            () => failed++, null);
        backend.Finish(AdShowResult.Rewarded);
        Check(ads.IsPresenting, "重入的新会话被旧回调收尾.");
        backend.Finish(AdShowResult.Failed);
        Check(failed == 3 && !ads.IsPresenting, "重入的第二次展示未独立结束.");
    }

    /// <summary>插屏预告时间、购买去广告、120 秒间隔与无库存同步回调的边界检查.</summary>
    private static void VerifyInterstitial()
    {
        // 使用本地时钟和可切换的去广告权益, 精确控制提示开始和结束之间的状态变化.
        var backend = new RecordingBackend { IsInterstitialReady = true };
        var flags = new List<bool>();
        var ads = new AntAdsService(backend, () => backend.Now, () => backend.NoAds, flags.Add);
        var closes = 0;
        var failed = 0;

        // 提示期间必须拒绝第二个全屏请求. 提示结束前购买去广告, 原插屏应结束且从未进入平台.
        var request = ads.ShowInterstitial("GameWin", () => closes++);
        Check(request.MoveNext() && request.Current is WaitForSecondsRealtime wait && wait.waitTime.Equals(0.7f),
            "未按实际时间等待提示.");
        ads.ShowRewarded("Busy", MsgLogger.RewardType.Coin, null, () => failed++, null);
        backend.NoAds = true;
        Check(!request.MoveNext() && flags.SequenceEqual(new[] { true, false }) && failed == 1 && closes == 1 &&
            backend.InterstitialCalls == 0 && !ads.IsPresenting, "提示期权益变化或互斥处理错误.");
        ads.SetBannerVisible(true);
        Check(!ads.IsBannerShowing, "已购买去广告后仍展示 Banner.");

        // 页面释放提示协程时也需要关闭提示并归还互斥权, 随后的无库存请求应能正常提交.
        backend.NoAds = false;
        var cancelled = ads.ShowInterstitial("GameWin", () => closes++);
        Check(cancelled.MoveNext() && ads.IsPresenting, "中止用例未进入提示阶段.");
        ((IDisposable)cancelled).Dispose();
        Check(!ads.IsPresenting && closes == 2 && !flags.Last() && backend.InterstitialCalls == 0,
            "释放提示协程后仍阻塞下一次点击.");

        // 无库存不弹提示, 仍向真实服务提交一次机会. 同步回调后平台再返回 false 时只关闭一次.
        backend.IsInterstitialReady = false;
        request = ads.ShowInterstitial("Restart_Active", () => closes++);
        Check(!request.MoveNext() && backend.InterstitialCalls == 1 && closes == 3 && !ads.IsPresenting,
            "无库存漏机会或重复关闭.");
        ads.SetBannerVisible(true);
        Check(ads.IsBannerShowing && ads.BannerHeight.Equals(100f), "Banner 状态或布局高度未透传.");

        // 实际激励结束后的第 119 秒仍拦截, 第 120 秒正好允许下一次插屏.
        ads.ShowRewarded("Booster", MsgLogger.RewardType.Slot, null, null, null);
        backend.Finish(AdShowResult.Dismissed);
        backend.Now = 119;
        Check(!ads.ShowInterstitial("Restart_Passive", () => closes++).MoveNext() && backend.InterstitialCalls == 1,
            "插屏间隔提前结束.");
        backend.Now = 120;
        Check(!ads.ShowInterstitial("Restart_Passive", () => closes++).MoveNext() && backend.InterstitialCalls == 2 &&
            closes == 5, "插屏间隔边界或回调次数错误.");

        // 上一次无库存没有占用间隔. 新一笔在 Show 返回 true 前同步关闭两次,
        // 首次关闭内重入的第二个插屏必须看到已经生效的冷却, 也要通知一次被拦截的页面.
        backend.CloseSynchronously = true;
        var reentered = false;
        request = ads.ShowInterstitial("GameWin", () =>
        {
            closes++;
            reentered = !ads.ShowInterstitial("Restart_Active", () => closes++).MoveNext();
        });
        Check(!request.MoveNext() && reentered && backend.InterstitialCalls == 3 && closes == 7 && !ads.IsPresenting,
            "插屏同步关闭时重入穿过冷却或重复交付终态.");
    }

    /// <summary>单次断言失败立即终止编辑器校验.</summary>
    /// <param name="condition">必须满足的结果.</param>
    /// <param name="message">失败说明.</param>
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    /// <summary>可控的本地广告后端, 只记录请求并模拟 SDK 的同步拒绝和重复通知.</summary>
    private sealed class RecordingBackend : IAntAdsBackend
    {
        private Action<AdShowResult> _pending; // 当前由测试控制的激励回调.
        internal float Now { get; set; } // 用例手动推进的游戏时间.
        internal bool NoAds { get; set; } // 用例可在插屏提示期间变更去广告权益.
        internal bool CloseSynchronously { get; set; } // 模拟展示已提交且在返回前收到重复关闭.
        public bool IsFullScreenBusy => this._pending != null;
        public bool IsInterstitialReady { get; set; }
        public bool IsBannerShowing { get; private set; }
        public float BannerHeight => 100f;
        internal AdShowContext Context { get; private set; } // 上一笔实际受理的激励上下文.
        internal int InterstitialCalls { get; private set; } // 实际展示请求计数.

        /// <inheritdoc />
        public void ShowRewarded(string placement, MsgLogger.RewardType reward, AdShowContext context,
            Action<AdShowResult> completed)
        {
            if (IsFullScreenBusy)
            {
                completed(AdShowResult.Failed);
                return;
            }
            Context = context;
            this._pending = completed;
        }

        /// <summary>先释放占用再投递结果, 同一个结束事件故意回放两次.</summary>
        /// <param name="result">本次要回放的激励结果.</param>
        internal void Finish(AdShowResult result)
        {
            var finish = this._pending;
            this._pending = null;
            finish(result);
            finish(result);
        }

        /// <inheritdoc />
        public bool ShowInterstitial(string placement, AdShowContext context, Action closed)
        {
            InterstitialCalls++;
            closed();
            if (CloseSynchronously)
                closed();
            return CloseSynchronously;
        }

        /// <inheritdoc />
        public void SetBannerVisible(bool show) => IsBannerShowing = show;
    }
}
#endif
