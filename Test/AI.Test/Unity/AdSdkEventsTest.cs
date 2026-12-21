using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>用 SDK 内置模型与实际点位映射回放双格式决策, 供训练端直接反读.</summary>
    internal static class AdSdkEventsTest
    {
        /// <summary>从一个全新安装开始, 回放插屏兜底和激励退回原常规档的完整生命周期.</summary>
        /// <param name="destination">Python 联调创建的临时文件路径, 未传时仅在内存核对.</param>
        internal static void Replay(string destination = null)
        {
            using var game = new ProbeGame();
            game.ConfigureBothFormats();
            game.Config.Tracking.ConfigVersion = "units-test";
            game.Config.Tracking.PolicyVersion = "policy-test";
            game.Config.ModelContext = static () => new AdModelContext
            {
                Country = "United States",
                DeviceBrand = "Test",
                OsVersion = "14",
                Language = "en",
                InstallDays = 0,
                ActiveDays7D = 1,
                SessionSeconds = 120,
                TodayPlayTime = 90
            };
            game.Start();

            // 冷启动时先点击两个未就绪的入口, 再从各自的首份 Base 实收建立模型历史.
            TestAssert.That(game.Loader.Requests.Count == 2 && !AdsManager.TryShowInterstitial("Restart") &&
                !AdsManager.TryShowRewarded("Revive", null), "冷启动误发梯度或提前提交展示.");
            PrepareProbe(game, AdFormat.INTER);
            PrepareProbe(game, AdFormat.REWARDED);

            // 插屏两档均失败, 激励后备加载成功. 插屏展示期间的激励点击只记忙碌, 不消耗激励的首次机会.
            game.Flow.OnAdLoadFailed(AdFormat.INTER, game.Config.InterstitialIds[1], "no fill", errorCode: 204);
            game.Flow.OnAdLoaded(AdFormat.REWARDED, game.Config.RewardedIds[1],
                info: new AdPlatformInfo { Network = "Test", ValueUsd = 0.008 });
            AdsManager.UpdateGameContext(new AdShowContext { LevelId = "007", UnitId = "round-i", Flag = "daily" });
            var interstitial = game.Show(AdFormat.INTER);
            interstitial.OnDisplayed();
            var results = new List<AdShowResult>();
            TestAssert.That(interstitial.AdUnitId == game.Config.InterstitialIds[0] &&
                !AdsManager.TryShowRewarded("Busy", results.Add), "插屏未垫播或未拦截全屏重入.");
            interstitial.OnAdClosed();

            // 关闭时插屏实收尚未到达, 等激励已提交再回传两次. 旧收入仍须保留原对局与库存.
            AdsManager.UpdateGameContext(new AdShowContext { LevelId = "008", UnitId = "round-r", Flag = "normal" });
            var rewarded = game.Show(AdFormat.REWARDED, results.Add, rewardType: "revive");
            interstitial.OnRevenuePaid(0.0052, "Test", "exact");
            interstitial.OnRevenuePaid(0.0099, "Duplicate", "exact");
            rewarded.OnRevenuePaid(0, "Test", "exact");
            rewarded.OnDisplayed();
            rewarded.OnRewardReceived();
            rewarded.OnRewardReceived();
            rewarded.OnAdClosed();
            rewarded.OnAdClosed();
            rewarded.OnRewardReceived();
            rewarded.OnRevenuePaid(0.008, "Duplicate", "exact");
            TestAssert.That(results.SequenceEqual([AdShowResult.Failed, AdShowResult.Rewarded]) && rewarded.AdUnitId == game.Config.RewardedIds[1],
                "激励退档、发奖或关闭次数错误.");

            // 再提交一次激励, 收到早到金额后平台报告展示失败. 失败估值和未确认金额均不能成为实收.
            var next = game.Loader.Requests.Last(item => item.Format == AdFormat.REWARDED);
            game.Flow.OnAdLoaded(next.Format, next.AdUnitId);
            var failed = game.Show(next.Format, results.Add);
            failed.OnRevenuePaid(0.01, "Test", "exact");
            failed.OnAdDisplayFailed(123, "display failed", new AdPlatformInfo { Network = "Test", ValueUsd = 0.007 });
            failed.OnRewardReceived();
            failed.OnAdClosed();
            TestAssert.That(results.Count == 3 && results.Last() == AdShowResult.Failed && AdsManager.Statistics.Read(AdFormat.INTER).Paid == 4 &&
                AdsManager.Statistics.Read(AdFormat.REWARDED).Paid == 4, "展示失败重复发奖、结束或计收.");

            // 直接核对真实映射, 重传去重由训练端另行验证, 避免将 SDK 的重复投递隐藏在聚合中.
            var names = game.Rows.Select(item => item.Name).ToHashSet();
            TestAssert.That(names.SetEquals(["ls_ad_decision", "ls_ad_snapshot", "ls_ad_request", "ls_ad_load",
                    "ls_ad_opportunity", "ls_fail_display", "ad_impression"]) && game.Rows.All(item => item.Data.Count <= 25) &&
                game.Rows.Count(row => row.Name == "ad_impression") == 8 &&
                game.Rows.Count(row => row.Name == "ls_ad_request") == game.Loader.Requests.Count,
                "七点位、参数数量或收入笔数错误.");
            if (destination == null)
                return;

            // 文件仅用于测试进程间传输, 由调用方提供全新路径并负责清理. 保留事件名和原始参数字典.
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(output, game.Rows.Select(row => new { name = row.Name, data = row.Data }));
        }

        /// <summary>用真实模型完成三次普通展示, 将 H 明确失败后的 N 留在途供后续回放.</summary>
        /// <param name="game">已从公开入口启动的独立安装.</param>
        /// <param name="format">只投递当前格式的回调.</param>
        private static void PrepareProbe(ProbeGame game, AdFormat format)
        {
            var units = game.Units(format);
            game.Play(format, units[0], 8);
            game.Flow.OnAdLoaded(format, units[0], info: new AdPlatformInfo { Network = "Test", ValueUsd = 0.003 });
            foreach (var ecpm in new[] { 6.5, 5.6 })
            {
                // 由当前模型决定中间两次实际加载的梯度, Base 仍由第二轮的原请求持有.
                var unit = game.Loader.Requests.Last(item => item.Format == format).AdUnitId;
                TestAssert.That(unit != units[0], "首笔到账后未启动模型梯度备货.");
                game.Play(format, unit, ecpm);
            }

            // 双格式应各发一次 H. 退档要核对实际发单和原决策, 同一个回调重复到达也只能发一次 N.
            var decision = game.Decision(format);
            TestAssert.That(Equals(decision["is_probe"], 1L) && game.Loader.Requests.Last() == (format, units[2]),
                $"内置模型未触发 P15 上探, format={format}, reason={decision["selection_reason"]}.");
            var count = game.Loader.Requests.Count;
            game.Flow.OnAdLoadFailed(format, units[2], "no fill", errorCode: 204);
            game.Flow.OnAdLoadFailed(format, units[2], "duplicate", errorCode: 204);
            TestAssert.That(game.Loader.Requests.Count == count + 1 && game.Loader.Requests.Last() == (format, units[1]) &&
                AdsManager.Statistics.Read(format).Probe.Starts.Count == 1 &&
                Equals(decision["decision_id"], game.Decision(format)["decision_id"]), "H 失败后重复发单、换轮或重复计次.");
        }
    }
}
