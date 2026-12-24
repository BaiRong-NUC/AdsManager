#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AntGame;
using AntGame.DailyChallenge;
using AntGame.LiveOps.Treetop;
using AntGame.Sdk.Ads;
using AntGame.UI;
using LSFramework.Ads;
using LSFramework.Ads.Utils.Logging;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif

/// <summary>隔离工程中的常驻回放器, 从 LoadingScene 启动, 用真实预制体和 SDK 验证 14 处版位.</summary>
public sealed partial class AntPlacementPlayback : MonoBehaviour
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly HashSet<string> Passed = new HashSet<string>(); // 按页面入口区分同名版位.
    private static string _step; // 失败日志保留最后一次等待或点击的位置.
    private static string _failure; // 捕获协程和回调内被 Unity 隔离的异常.
    public static int LifeTime { get; private set; } // 独立工程的生命时钟, 按秒推进自然恢复和离线消耗.
    public static DateTime RewardDay { get; private set; } // 每日奖励独立的本地日期, 不修改系统时钟和关卡日期.

#if UNITY_EDITOR
    /// <summary>从命令行启动独立编辑器副本, 进入 Play Mode 前检查隔离标记.</summary>
    public static void Run()
    {
        Require(Application.isBatchMode && IsIsolated(), "需要隔离工程和批处理模式");
        EditorApplication.delayCall += () =>
        {
            EditorSceneManager.OpenScene("Assets/AntGame/Scenes/LoadingScene.unity");
            EditorApplication.EnterPlaymode();
        };
    }
#endif

    /// <summary>核对独立公司名与产品名, 设备包还需匹配独立的应用标识.</summary>
    /// <returns>允许在该副本中设置回放初始值时为真.</returns>
    private static bool IsIsolated() => Application.companyName == "AntOffline" &&
        Application.productName.StartsWith("AntPlacementQA", StringComparison.Ordinal) &&
        (Application.isEditor || Application.identifier == "com.pixel.ants.colony.placementqa");

    /// <summary>只在独立测试空间准备一位已过教程的玩家, 当日挑战与奖励使用独立进度.</summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Prepare()
    {
        if (!IsIsolated())
            return;
        // 主线把头像解锁提前到通过第 1 关. 用同时解锁头像和每日挑战的玩家检查大厅, 各关仍按各自的关号加载.
        var unlockedLevel = Math.Max(PlayerProfileService.AvatarUnlockClearedLevel + 1, DailyChallengeService.UnlockLevel);
        PlayerPrefs.SetString("nf_current_level", unlockedLevel.ToString(System.Globalization.CultureInfo.InvariantCulture));
        PlayerPrefs.SetInt("profile_frame_index", 4);
        PlayerPrefs.DeleteKey("home_avatar_unlock_played");
        PlayerPrefs.SetInt("dailyChallengeGuideShown", 1);
        PlayerPrefs.SetInt("dailyChallengeUnlockAnimShown", 1);
        PlayerPrefs.DeleteKey(DailyChallengeService.PrefsKey);
        PlayerPrefs.DeleteKey("daily_reward_period");
        PlayerPrefs.DeleteKey("ab_free_revive_shown");

        // 固定奖励日序号为 20000, 正好从两日和五日轮换的第一天开始. 清除上一轮遗留的生命计时.
        RewardDay = new DateTime(1970, 1, 1, 23, 0, 0).AddDays(20000);
        LifeTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        PlayerPrefs.DeleteKey("life_infinite_tick_unix");
        PlayerPrefs.DeleteKey("life_next_regen_unix");
        PlayerPrefs.SetString("wallet_2", "5");
        // 两种安装分别只留下一个去广告旧键. 同时保留一笔 15 分钟的无限生命, 覆盖旧整型和 Game.Save 字符串两种存档.
#if UNITY_IOS
        PlayerPrefs.SetInt("RemoveAD", 1);
        PlayerPrefs.DeleteKey("wallet_20");
        PlayerPrefs.SetInt("wallet_102", 900);
#else
        PlayerPrefs.DeleteKey("RemoveAD");
        PlayerPrefs.SetString("wallet_20", "1");
        PlayerPrefs.SetString("wallet_102", "900");
#endif
        PlayerPrefs.DeleteKey("ant_speedup_free_unlocked");
        PlayerPrefs.DeleteKey("ant_speedup_free_claimed");
        PlayerPrefs.DeleteKey("tmp_value");
        // 上一轮爬塔有未结算进度, 模拟跨过三日活动边界的回流玩家.
        var previous = new TreetopService.SaveData { progress = 1, cycleStartUtcTicks = DateTime.UtcNow.AddDays(-4).Ticks };
        PlayerPrefs.SetString("treetopSave_v1", JsonUtility.ToJson(previous));
        PlayerPrefs.Save();
        Application.logMessageReceived += Monitor;
    }

    /// <summary>只观察本轮脚本异常, 普通业务失败由每个场景验证其终态.</summary>
    /// <param name="message">Unity 日志正文.</param>
    /// <param name="trace">异常调用位置.</param>
    /// <param name="type">本次日志级别.</param>
    private static void Monitor(string message, string trace, LogType type)
    {
        if (type == LogType.Exception || type == LogType.Assert ||
            type == LogType.Error && message.Contains("[AdsManager]"))
            _failure ??= message + Environment.NewLine + trace;
    }

    /// <summary>只为本次验收创建一个执行器, 启动和广告初始化由游戏自身完成.</summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Launch()
    {
        if (!IsIsolated())
            return;
        var runner = new GameObject(nameof(AntPlacementPlayback));
        DontDestroyOnLoad(runner);
        runner.AddComponent<AntPlacementPlayback>();
    }

    /// <summary>按真实页面导航顺序执行, 任一检查失败均返回非零退出码.</summary>
    private async void Start()
    {
        var code = 1;
        try
        {
            // 等待游戏自己初始化真实服务、平台和加载器, 不由测试入口代为启动.
            await Until(() => GameSession.IsReady && UiHub.IsReady && UiHub.IsShown<HomeView>() &&
                AdsManager.IsInterstitialReady() && AdsManager.IsRewardedReady(), "大厅和双格式 Base", 75);
            await Wait(1.5f);
#if UNITY_EDITOR
            // 无窗口批处理没有桌面焦点. 在编辑器里向启动器投递前台通知, 设备上沿用真实生命周期.
            var boot = FindFirstObjectByType<AntGame.Bootstrap.AntAppBootstrapper>();
            boot.SendMessage("OnApplicationPause", false);
            boot.SendMessage("OnApplicationFocus", true);
#endif
            Require(AdsManager.State.MaxReady && AdsManager.State.FirebaseReady && AdsManager.State.AttributionReady,
                "离线平台未全部就绪");
            VerifyRestoredEntitlement();
            await VerifyService();
            await VerifyHomeBindings();
            await VerifyActivity();
            await VerifyLife();
            await VerifyDaily();
            await VerifyGameplay();
            await VerifyRetries();
            await VerifySettlement();
            await VerifyPurchases();
            await VerifyActivityBalance();

            // 结束时也要检查所有异步任务都已经交回全屏权和转场状态.
            await Until(() => !Busy() && !GameSession.IsBusy && !SceneTransitionOverlay.IsPlaying, "最终界面释放");
            Require(Passed.Count == 14 && PlaybackPlatform.Pending == null && !SceneTransitionOverlay.HasHeldCover,
                "版位覆盖或转场状态不完整");
            await Until(() => Count("ls_ad_request") == Count("ls_ad_load"), "最后一轮补货结果");
            VerifyReceipts();
            AdsManager.FlushTracking();
            Debug.Log($"ANT_PLAY PASS pages={Passed.Count} shows={PlaybackPlatform.Shows} banner={PlaybackPlatform.BannerCreates}");
            code = 0;
        }
        catch (Exception exception)
        {
            AdsLog.Error($"ANT_PLAY FAIL {_step} {exception}");
        }
        finally
        {
            Application.logMessageReceived -= Monitor;
#if UNITY_EDITOR
            EditorApplication.Exit(code);
#else
            Application.Quit(code);
#endif
        }
    }

    /// <summary>等待帧驱动的状态收敛, 每次等待使用真实时间上限以识别暂停或动画卡死.</summary>
    /// <param name="condition">必须由游戏自身达成的条件.</param>
    /// <param name="step">超时或异常时报告的步骤.</param>
    /// <param name="seconds">允许等待的真实秒数.</param>
    /// <returns>状态达成时完成的帧任务.</returns>
    private static async Awaitable Until(Func<bool> condition, string step, float seconds = 15f)
    {
        _step = step;
        var end = Time.realtimeSinceStartup + seconds;
        while (!condition())
        {
            Require(_failure == null && Time.realtimeSinceStartup < end, _failure ?? "等待超时 " + step);
            await Awaitable.NextFrameAsync();
        }
        Require(_failure == null, _failure);
    }

    /// <summary>让界面实际播放指定时长的非缩放动画.</summary>
    /// <param name="seconds">真实秒数.</param>
    /// <returns>时间达到后完成的任务.</returns>
    private static Awaitable Wait(float seconds)
    {
        var end = Time.realtimeSinceStartup + seconds;
        return Until(() => Time.realtimeSinceStartup >= end, _step);
    }

    /// <summary>中断失败的场景并保留准确的失败原因.</summary>
    /// <param name="ok">本次断言结果.</param>
    /// <param name="message">不满足时的业务原因.</param>
    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    /// <summary>访问脚本已经绑定的真实控件或动画状态, 字段迁移时显式失败.</summary>
    /// <typeparam name="T">控件或状态类型.</typeparam>
    /// <param name="owner">持有字段的实际页面或场景对象.</param>
    /// <param name="name">脚本中的字段名.</param>
    /// <returns>字段当前值.</returns>
    private static T Read<T>(object owner, string name)
    {
        var field = owner.GetType().GetField(name, Members) ?? throw new MissingFieldException(owner.GetType().Name, name);
        return (T)field.GetValue(owner);
    }

    /// <summary>把点击投递给已启用、可交互的真实按钮, 保留其绑定的全部监听器.</summary>
    /// <param name="button">经过预制体和页面初始化绑定的按钮.</param>
    private static void Click(Button button)
    {
        if (button == null)
            throw new MissingReferenceException("按钮尚未绑定 " + _step);
        Require(button.isActiveAndEnabled && button.IsInteractable(), $"按钮不可用 {button.name} / {_step}");
        var pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
        Require(ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler), "按钮未绑定点击处理");
    }

    /// <summary>记录已通过的唯一页面, 同名版位按不同调用位置计数.</summary>
    /// <param name="name">页面名称及业务入口.</param>
    private static void Pass(string name)
    {
        Require(Passed.Add(name), "重复计算了版位 " + name);
        Debug.Log("ANT_PLAY page PASS " + name);
    }

    /// <summary>设备包在实际屏幕上留存关键帧. 编辑器无图形批处理只执行状态断言.</summary>
    /// <param name="name">场景的固定英文文件名, 只写独立包自己的持久化目录.</param>
    /// <returns>留出一帧渲染并等待像素交给截图队列.</returns>
    private static async Awaitable Capture(string name)
    {
        if (Application.isEditor)
            return;
        ScreenCapture.CaptureScreenshot("AntCheck-" + name + ".png");
        await Wait(0.15f);
    }

    /// <summary>同时检查游戏提示和 SDK 正在进行的展示.</summary>
    /// <returns>两层任意一层仍占用时为真.</returns>
    private static bool Busy() => AdsManager.IsFullScreenBusy || AntAdsService.Current.IsPresenting;

    /// <summary>检验静态场景对内存点位的影响, 过滤掉其他名称的正常事件.</summary>
    /// <param name="name">原始点位名称.</param>
    /// <returns>本轮命中次数.</returns>
    private static int Count(string name) => PlaybackPlatform.Events.Count(row => row.Name == name);

    /// <summary>检查展示携带的业务快照, 确保广告关闭后仍然归属请求当时的对局.</summary>
    /// <param name="placement">实际按钮对应的广告版位.</param>
    /// <param name="inGame">是否应该携带开局上下文.</param>
    private static void CheckContext(string placement, bool inGame)
    {
        var row = PlaybackPlatform.Events.Last(item => item.Name == "ls_ad_opportunity").Fields;
        Require((string)row["placement"] == placement, "版位不匹配 " + placement);
        if (inGame)
        {
            Require((string)row["unit_id"] == LevelRunAnalytics.NearlyUnitId &&
                (string)row["level_id"] == LevelRunAnalytics.NearlyLevelId &&
                (string)row["flag"] == LevelRunAnalytics.NearlyFlag, "展示使用了其他关卡的上下文");
        }
        else
        {
            Require(!row.ContainsKey("unit_id") && !row.ContainsKey("level_id") && !row.ContainsKey("flag"),
                "大厅展示继承了上一局的标识");
        }
    }
}
#endif
