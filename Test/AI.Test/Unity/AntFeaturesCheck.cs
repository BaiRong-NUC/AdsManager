#if UNITY_EDITOR
using System;
using System.IO;
using AntGame;
using AntGame.Sdk.Ads;
using LongSuo.Log;
using LSFramework.Ads;
using LSFramework.Ads.Decision.Data;
using UnityEngine;

/// <summary>只由隔离工程的 AntHostCheck 调用, 验证真实的宿主读取入口及本地覆盖规则.</summary>
public static partial class AntHostCheck
{
    /// <summary>在启动厂商 SDK 之前验证游戏的八项模型输入, 存档保留在本轮校验目录.</summary>
    /// <param name="config">Ant 配置工厂交付给 AdsManager 的正式配置.</param>
    private static void VerifyModelContext(AdsConfig config)
    {
        var root = Path.Combine(Application.dataPath, "..", "Library", "AntFeatures", Guid.NewGuid().ToString("N"));
        VerifyDeviceFields();
        VerifyForegroundClock();
        VerifyLedger(Path.Combine(root, "Fresh"));
        VerifyUpgrade(Path.Combine(root, "Upgrade"));
        VerifyRecovery(Path.Combine(root, "Recovery"));

        // 配置工厂可由工具单独调用. 没有启动场景时不能把未采集的时长和活跃天数当成零.
        var beforeBoot = config.ModelContext();
        Check(beforeBoot.Country == AdsManager.State.CountryCode && beforeBoot.SessionSeconds == null &&
            beforeBoot.ActiveDays7D == null && beforeBoot.OsVersion == "UNKNOWN", "启动前读取配置产生了虚假观测.");

        // 生产配置只读已缓存的设备信息与台账. 编辑器应保留手机硬件未知, 系统语言直接取 Unity.
        AntAdFeatures.BeginSession(null, false);
        var installDay = AntAdFeatures.Current.Initialize(Path.Combine(root, "Integration"));
        var initial = config.ModelContext();
        Check(installDay != null && initial.Country == AdsManager.State.CountryCode &&
            initial.DeviceBrand == "UNKNOWN" && initial.OsVersion == "UNKNOWN" &&
            initial.Language == AntDeviceFeatures.LanguageCode(Application.systemLanguage) &&
            initial.InstallDays == 0 && initial.ActiveDays7D == 1 && initial.SessionSeconds >= 0 &&
            initial.TodayPlayTime == 0, "Ant 生产配置未读取完整的首装特征.");

        // 未初始化 AdsManager 时 FirebaseReporter 没有出口. 结算仍需在本地生效, 同一局重复调用被拦截.
        MsgLogger.levelUniId = "main-a";
        LevelRunAnalytics.ResetForNewRun("13", MsgLogger.levelUniId, "normal");
        MsgLogger.EndLevel("13", "normal", "1650", false);
        MsgLogger.EndLevel("13", "normal", "9999", false, LevelRunAnalytics.MethodRestart);
        Check(config.ModelContext().TodayPlayTime == 1, "首次失败结算丢失或重复结算穿过关卡保护.");

        // 复活后允许重结算同一局, 每日挑战使用另一局标识. 毫秒先求和再向下取整.
        MsgLogger.ContinueLevel("13", "normal", "coin");
        MsgLogger.EndLevel("13", "normal", "2800", true);
        MsgLogger.levelUniId = "daily-b";
        LevelRunAnalytics.ResetForNewRun("12-21", MsgLogger.levelUniId, "daily");
        MsgLogger.EndLevel("12-21", "daily", "500", false, LevelRunAnalytics.MethodReturnHome);
        var after = config.ModelContext();
        Check(initial.TodayPlayTime == 0 && after.TodayPlayTime == 3 && after.SessionSeconds >= initial.SessionSeconds,
            "复活、每日挑战或后续结算改变了已冻结的输入.");
        Debug.Log("QA139 Ant model context 8 fields, UTC window, recovery, foreground and level_end PASS");
    }

    /// <summary>验证真实移动端使用的品牌清洗、主版本截取和系统语言映射.</summary>
    private static void VerifyDeviceFields()
    {
        // 系统缺失时保留 UNKNOWN, 手机型号和 Android API 说明串都不应作为主版本传入.
        Check(AntDeviceFeatures.NormalizeBrand(" Samsung ") == "samsung" &&
            AntDeviceFeatures.NormalizeBrand("unknown") == "UNKNOWN" &&
            AntDeviceFeatures.NormalizeBrand(null) == "UNKNOWN", "厂商品牌归一化错误.");
        Check(AntDeviceFeatures.MajorVersion("14") == "14" && AntDeviceFeatures.MajorVersion("18.2.1") == "18" &&
            AntDeviceFeatures.MajorVersion("Android OS 14 / API-34") == "UNKNOWN" &&
            AntDeviceFeatures.MajorVersion(null) == "UNKNOWN", "系统主版本处理错误.");

        // 两种中文书写习惯应与中文同码, 游戏自身不支持的系统语言也要按原值记录.
        Check(AntDeviceFeatures.LanguageCode(SystemLanguage.ChineseTraditional) == "zh" &&
            AntDeviceFeatures.LanguageCode(SystemLanguage.ChineseSimplified) == "zh" &&
            AntDeviceFeatures.LanguageCode(SystemLanguage.English) == "en" &&
            AntDeviceFeatures.LanguageCode(SystemLanguage.Finnish) == "fi" &&
            AntDeviceFeatures.LanguageCode(SystemLanguage.Unknown) == "UNKNOWN", "系统语言映射错误.");
    }

    /// <summary>控制单调时钟, 验证焦点、暂停的两种交错顺序和重启边界.</summary>
    private static void VerifyForegroundClock()
    {
        var day = DateTime.UtcNow.Date;
        var session = new AntAdFeatures(day, 100, null, false);
        session.SetFocused(false, 102.75);
        session.SetPaused(true, 103);
        session.SetPaused(false, 150);
        Check(session.Read("US", day, 160).SessionSeconds == 2, "尚未获得焦点就提前恢复会话计时.");

        // 重复获得焦点不能重置起点. 后一次暂停先到达, 焦点先恢复时仍需阻止后台时间进入模型.
        session.SetFocused(true, 160);
        session.SetFocused(true, 161);
        session.SetPaused(true, 162.5);
        session.SetFocused(false, 163);
        session.SetFocused(true, 172);
        Check(session.Read("US", day, 173).SessionSeconds == 5, "暂停回调乱序或分段舍入导致累计错误.");
        session.SetPaused(false, 180);
        var input = session.Read("JP", day.AddDays(1), 185);
        Check(input.SessionSeconds == 10 && input.Country == "JP", "跨日错误重置了进程会话或复用了旧地区.");
        var restart = new AntAdFeatures(day, 200, null, false);
        Check(restart.Read("US", day, 200).SessionSeconds == 0, "新进程继承了旧会话时长.");
    }

    /// <summary>用跨闰日的 UTC 日期验证新安装、重启、跨日与非连续活跃窗口.</summary>
    /// <param name="directory">本场景独占的活动存档目录.</param>
    private static void VerifyLedger(string directory)
    {
        var day = new DateTime(2024, 2, 28, 0, 0, 0, DateTimeKind.Utc);
        var ledger = AntActivityLedger.Open(directory, day, null, false);
        ledger.MarkActive(day);
        CheckDay(ledger, day, 0, 1, 0);

        // 每次取最新有效终值, 非法值不得覆盖. 重启后仍要识别已经记录过的 unit_id.
        ledger.Settle(day, "one", "2700");
        ledger.Settle(day, "one", "-10");
        ledger.Settle(day, "two", "400");
        CheckDay(ledger, day, 0, 1, 3);
        var restored = AntActivityLedger.Open(directory, day, "20200101", true);
        CheckDay(restored, day, 0, 1, 3);
        restored.Settle(day, "one", "3800");
        CheckDay(restored, day, 0, 1, 4);

        // 午夜首个 Update 之前读取的前台快照也要切到新日, 读取自身不能改写昨天的存档.
        CheckDay(restored, day.AddDays(1), 1, 2, 0);
        CheckDay(restored, day, 0, 1, 4);
        restored.MarkActive(day.AddDays(1));
        restored.MarkActive(day.AddDays(6));
        CheckDay(restored, day.AddDays(6), 6, 3, 0);
        restored.MarkActive(day.AddDays(7));
        CheckDay(restored, day.AddDays(7), 7, 3, 0);

        // 连续开满一周后每天重复进入仍然只有七天. 长时间处于后台时不应凭空增加前台记录.
        for (var index = 8; index <= 14; index++)
            restored.MarkActive(day.AddDays(index));
        CheckDay(restored, day.AddDays(14), 14, 7, 0);
        var background = new AdModelContext();
        restored.Fill(ref background, day.AddDays(22), false);
        Check(background.ActiveDays7D == 0, "后台跨完整窗口后仍有活跃日.");
        restored.MarkActive(day.AddDays(22));
        CheckDay(restored, day.AddDays(22), 22, 1, 0);
    }

    /// <summary>验证升级当天只采样已知信息, 次日恢复游玩时长, 第七个日期恢复活跃数.</summary>
    /// <param name="directory">用于验证旧安装日和不同缺失状态的目录.</param>
    private static void VerifyUpgrade(string directory)
    {
        var day = new DateTime(2026, 1, 1);
        var ledger = AntActivityLedger.Open(directory, day, "20251230", true);
        ledger.Settle(day, "partial", "300000");
        CheckDay(ledger, day, 2, null, null);
        var restored = AntActivityLedger.Open(directory, day.AddDays(1), null, true);
        CheckDay(restored, day.AddDays(1), 3, null, 0);
        restored.MarkActive(day.AddDays(5));
        CheckDay(restored, day.AddDays(5), 7, null, 0);
        restored.MarkActive(day.AddDays(6));
        CheckDay(restored, day.AddDays(6), 8, 4, 0);

        // 有旧进度却没有日期, 或日期本身损坏时都不能重置为首装第零天.
        var missing = AntActivityLedger.Open(Path.Combine(directory, "Missing"), day, null, true);
        CheckDay(missing, day, null, null, null);
        var next = AntActivityLedger.Open(Path.Combine(directory, "Missing"), day.AddDays(1), null, true);
        CheckDay(next, day.AddDays(1), null, null, 0);
        var invalid = AntActivityLedger.Open(Path.Combine(directory, "Invalid"), day, "20250229", false);
        CheckDay(invalid, day, null, null, null);
    }

    /// <summary>验证时钟回拨、失败重试和文件损坏时的覆盖保护.</summary>
    /// <param name="directory">允许注入失败和损坏文件的测试专用目录.</param>
    private static void VerifyRecovery(string directory)
    {
        var day = new DateTime(2026, 1, 3);
        var ledger = AntActivityLedger.Open(directory, day, null, false);
        var file = Directory.GetFiles(directory, "*.json")[0];
        ledger.Settle(day, "a", "5000");
        ledger.Settle(day.AddDays(-1), "before", "17000");
        CheckDay(ledger, day.AddDays(-1), null, null, null);
        CheckDay(ledger, day, 0, 1, 5);

        // 锁定临时文件模拟写入中断. 原存档应能独立恢复, 解锁后保存内存里的最新值.
        using (File.Open(file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            ledger.Settle(day, "a", "8000");
            CheckDay(ledger, day, 0, 1, 8);
            CheckDay(AntActivityLedger.Open(directory, day, null, true), day, 0, 1, 5);
        }
        ledger.Save();
        CheckDay(AntActivityLedger.Open(directory, day, null, true), day, 0, 1, 8);

        // 完整 JSON 缺少必要字段时也不能当作一份零进度的新装记录.
        File.WriteAllText(file, "{}");
        var recovered = AntActivityLedger.Open(directory, day, "20251231", true);
        CheckDay(recovered, day, 3, null, null);
    }

    /// <summary>核对同一时点的三个按日统计值, 可空类型区分未知和真实零值.</summary>
    /// <param name="ledger">正在验证的游戏活动记录.</param>
    /// <param name="day">模拟的前台选档日期.</param>
    /// <param name="install">预期安装天数.</param>
    /// <param name="active">预期七日活跃天数.</param>
    /// <param name="play">预期当日已结算秒数.</param>
    private static void CheckDay(AntActivityLedger ledger, DateTime day, int? install, int? active, long? play)
    {
        var input = new AdModelContext();
        ledger.Fill(ref input, day, true);
        Check(input.InstallDays == install && input.ActiveDays7D == active && input.TodayPlayTime == play,
            $"{day:yyyyMMdd} 预期安装/活跃/游玩为 {install}/{active}/{play}, 实际为 " +
            $"{input.InstallDays}/{input.ActiveDays7D}/{input.TodayPlayTime}.");
    }
}
#endif
