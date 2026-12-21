using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    internal static class AdProbeEntryTest
    {
        private const string Base = "f5633c43d560e0a1"; // 美国插屏真实配置中的常备基准.
        private const string Low = "8af4fad53a5d63fe"; // P5, 常规末价 5.6 命中的梯度.
        private const string High = "7d4c0e226ab22057"; // P15, 提档后判定价 7 命中的梯度.

        /// <summary>运行中停用上探后主动预加载, 保留真实发单返回值和恢复来源.</summary>
        internal static void ManualRecovery()
        {
            using var game = new ProbeGame();
            game.Config.ApplyAndroidInterstitial();
            game.Config.Model = _ => Task.FromResult<double?>(5.6);
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.INTER, Base);
            foreach (var price in new[] { 8d, 6.5, 5.6 })
                game.Play(AdFormat.INTER, Low, price);

            // 停用后恢复到常规 P5, 旧 P15 仍在途. 重复手动预加载只能等待原请求的终态.
            game.Config.InterstitialProbe.Enabled = false;
            TestAssert.That(!AdsManager.TryPreloadInterstitial() && !AdsManager.TryPreloadInterstitial() &&
                game.Loader.Requests.Last().AdUnitId == High, "手动恢复绕过了高档在途限制.");

            // 明确失败后仅执行最新常规需求. 发单归属恢复轮, 不再从原上探轮补发 P5.
            game.Flow.OnAdLoadFailed(AdFormat.INTER, High);
            var request = game.Rows.Last(row => row.Name == "ls_ad_request").Data;
            var summary = game.Decision(AdFormat.INTER);
            TestAssert.That(Equals(summary["last_probe_result"], "Disabled") && Equals(summary["is_probe"], 0L) &&
                Equals(request["load_reason"], "ProbeRecovery") && Equals(request["ad_unit_name"], Low) &&
                Equals(request["decision_id"], summary["decision_id"]), "恢复原因、发单单元或决策归属错误.");
        }

        /// <summary>内置模型从冷启动开始, 验证美国插屏提档与旧库存实收归属.</summary>
        internal static void UsColdStart()
        {
            using var game = new ProbeGame();
            game.Config.ApplyAndroidInterstitial();
            game.Start();
            TestAssert.That(game.Reads == 1 && game.Loader.Requests.Single() == (AdFormat.INTER, Base) && !AdsManager.TryPreloadRewarded(),
                "只配置美国插屏时首轮应只请求基准.");

            // 首次 Base 到账 8, 内置预测约 6.660 命中 P5. 后续实收 6.5、5.6 时预测约 5.376, 由 P5 上探 P15.
            game.Play(AdFormat.INTER, Base, 8);
            game.Flow.OnAdLoaded(AdFormat.INTER, Base);
            var baseline = game.Rows.Last(item => item.Name == "ls_ad_request" && Equals(item.Data["ad_unit_name"], Base)).Data;
            game.Play(AdFormat.INTER, Low, 6.5);
            game.Play(AdFormat.INTER, Low, 5.6);
            var decision = game.Decision(AdFormat.INTER);
            var request = game.Rows.Last(item => item.Name == "ls_ad_request").Data;
            TestAssert.That(game.Reads == 4 && game.Loader.Requests.Select(item => item.AdUnitId).SequenceEqual([Base, Base, Low, Low, High]) &&
                Equals(decision["is_probe"], 1L) && Equals(decision["decision_country"], "US") && Equals(decision["probe_ecpm"], 7d) &&
                Equals(request["ad_unit_name"], High) && Equals(decision["ecpm_lag_1"], 5.6d) &&
                Math.Abs((double)request["predicted_value"] - 5.376059280999263) < 1e-8 &&
                Equals(decision["reference_ecpm"], request["predicted_value"]), "内置模型接入后上探未命中 P15.");

            // 游戏展示提示前反复预览. 高档仍在途时可使用旧 Base, 预览不能绑定首次机会或阻止后面的 P5 退档.
            var beforePreview = game.Rows.Count;
            TestAssert.That(AdsManager.IsInterstitialReady() && AdsManager.IsInterstitialReady() &&
                game.Rows.Count == beforePreview && game.Reads == 4, "上探预览提前消耗了机会或改变了本轮预测.");

            // P15 无填充后只发 P5, 两档各用独立请求键. P5 在途或也失败时重复预加载均不增加请求.
            game.Flow.OnAdLoadFailed(AdFormat.INTER, High, "no fill");
            var normal = game.Rows.Last(item => item.Name == "ls_ad_request").Data;
            TestAssert.That(Equals(normal["ad_unit_name"], Low) && Equals(normal["load_reason"], "ProbeNormal") &&
                Equals(normal["decision_id"], decision["decision_id"]) && !Equals(normal["ad_unique_id"], request["ad_unique_id"]) &&
                Equals(normal["predicted_value"], request["predicted_value"]) && !AdsManager.TryPreloadInterstitial() &&
                game.Reads == 4, "P15 失败后的原常规档发单错误.");
            game.Flow.OnAdLoadFailed(AdFormat.INTER, Low, "no fill");
            TestAssert.That(!AdsManager.TryPreloadInterstitial() && AdsManager.TryShowInterstitial("GameWin"), "上探失败未复用旧基准.");
            var session = game.Presenter.Requests.Last();
            session.OnDisplayed();
            session.OnAdClosed();
            session.OnRevenuePaid(0.0052, "Test", "exact");
            session.OnRevenuePaid(0.0052, "Test", "exact");
            var paid = game.Rows.Single(row => row.Name == "ad_impression" && Equals(row.Data["decision_id"], decision["decision_id"])).Data;
            TestAssert.That(Equals(paid["value"], 0.0052d) && Equals(paid["ad_unique_id"], baseline["ad_unique_id"]) &&
                Equals(paid["load_decision_id"], baseline["decision_id"]) && game.Rows.Count(row => row.Name == "ls_ad_snapshot") == 5,
                "旧库存、迟到实收或首轮决策快照归属错误.");
        }

        /// <summary>通过公开入口分别启用激励与插屏, 检查全屏互斥、授权范围和奖励只交付一次.</summary>
        internal static void DualFormat()
        {
            foreach (var enableRewarded in new[] { false, true })
            {
                // 首测仅启用插屏, 另一组模拟未来激励单独开启. 同一模型为两个格式各选常规第一档.
                using var game = new ProbeGame();
                game.Config.ApplyAndroidInterstitial();
                game.Config.RewardedIds = ["rv-base", "rv-low", "rv-high"];
                game.Config.RewardedBoundaries = [7];
                game.Config.RewardedProbe.Enabled = enableRewarded;
                game.Config.RewardedProbe.ConfirmAscendingFloors = _ => true;
                game.Config.Model = _ => Task.FromResult<double?>(5.6);
                game.Start();
                game.Flow.OnAdLoaded(AdFormat.INTER, Base);
                game.Flow.OnAdLoaded(AdFormat.REWARDED, "rv-base");
                foreach (var price in new[] { 8d, 6.5, 5.6 })
                {
                    game.Play(AdFormat.INTER, Low, price);
                    game.Play(AdFormat.REWARDED, "rv-low", price);
                }

                // 5.6 × 1.25 恰好为激励分界 7. 插屏先绑定高档, 期间激励被拦截且不能消耗首次机会.
                var rewarded = game.Decision(AdFormat.REWARDED);
                TestAssert.That(Equals(game.Decision(AdFormat.INTER)["is_probe"], 1L) &&
                    Equals(rewarded["is_probe"], enableRewarded ? 1L : 0L) &&
                    game.Loader.Requests.Count(item => item.AdUnitId == "rv-high") == (enableRewarded ? 1 : 0),
                    "双格式开关、等值分界或独立限次错误.");
                game.Flow.OnAdLoaded(AdFormat.INTER, High);
                var results = new List<AdShowResult>();
                TestAssert.That(AdsManager.TryShowInterstitial("GameWin") &&
                    !AdsManager.TryShowRewarded("Revive", results.Add), "插屏未拦住重复全屏请求.");
                var interstitial = game.Presenter.Requests.Last();
                interstitial.OnDisplayed();
                interstitial.OnAdClosed();

                // 释放全屏权后激励可独立尝试. 高档失败先回到原常规档, 普通组直接提交普通梯度.
                if (enableRewarded)
                {
                    TestAssert.That(!AdsManager.TryPreloadRewarded() && game.Loader.Requests.Last(pair => pair.Format == AdFormat.REWARDED).AdUnitId == "rv-high",
                        "高档仍在途时并发加载了激励常规档.");
                    game.Flow.OnAdLoadFailed(AdFormat.REWARDED, "rv-high");
                    TestAssert.That(game.Loader.Requests.Last() == (AdFormat.REWARDED, "rv-low"), "激励未回到原常规档.");
                }
                game.Flow.OnAdLoaded(AdFormat.REWARDED, "rv-low");
                AdsManager.UpdateGameContext(new AdShowContext { UnitId = "round", Flag = "daily" });
                TestAssert.That(AdsManager.TryShowRewarded("Revive", results.Add, rewardType: "revive"),
                    "插屏释放后激励未启动.");
                var session = game.Presenter.Requests.Last();
                var submitted = game.Rows.Last(item => item.Name == "ls_ad_opportunity").Data;
                session.OnDisplayed();
                session.OnRewardReceived();
                session.OnRewardReceived();
                session.OnAdClosed();
                session.OnAdClosed();
                session.OnRevenuePaid(0, "Test", "exact");
                var paid = game.Rows.Last(row => row.Name == "ad_impression").Data;
                TestAssert.That(results.SequenceEqual([AdShowResult.Failed, AdShowResult.Rewarded]) && Equals(submitted["is_first_opportunity"], 1L) &&
                    Equals(paid["ad_unit_name"], "rv-low") && Equals(paid["reward_type"], "revive") &&
                    Equals(paid["decision_id"], rewarded["decision_id"]) && Equals(paid["value"], 0d) &&
                    AdsManager.Statistics.Read(AdFormat.REWARDED).Probe.Starts.Count == (enableRewarded ? 1 : 0),
                    "激励错误消耗首次机会、重复发奖或实收归属错误.");
            }
        }

        /// <summary>重启后切换国家再返回, 冷却和上一轮展示恢复起点都必须沿用原安装记录.</summary>
        internal static void RegionAndRestart()
        {
            using var game = new ProbeGame();
            game.Config.ApplyAndroidInterstitial();
            game.Config.Model = _ => Task.FromResult<double?>(5.6);
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.INTER, Base);
            foreach (var price in new[] { 8d, 6.5, 5.6 })
                game.Play(AdFormat.INTER, Low, price);
            TestAssert.That(Equals(game.Decision(AdFormat.INTER)["is_probe"], 1L), "首次历史满足条件却未上探.");

            // 模拟退出未消费的上探. 重启后已用次数与结束序号必须恢复, 初始选档只做常规准备.
            AdsManager.StopSimulation();
            game.Country = "JP";
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.INTER, Base);
            foreach (var price in new[] { 8d, 6.5, 5.6 })
                game.Play(AdFormat.INTER, Low, price);
            var japan = game.Decision(AdFormat.INTER);
            TestAssert.That(Equals(japan["decision_country"], "JP") && Equals(japan["is_probe"], 0L)
                && Equals(japan["selection_reason"], "ProbeDisabled"), "美国预设错误放行其他国家.");

            // 再次回到美国, 具备完整连跌窗口但冷却尚未结束. 跨国普通展示计数仅按格式累计.
            game.Country = "美国";
            foreach (var price in new[] { 8d, 6.5, 5.6 })
                game.Play(AdFormat.INTER, Low, price);
            var current = game.Decision(AdFormat.INTER);
            TestAssert.That(Equals(current["selection_reason"], "Cooldown") && Equals(current["probe_count_24h"], 1L) &&
                Equals(current["normal_shows_since_probe"], 6L) && Equals(current["last_probe_result"], "Stopped") &&
                game.Loader.Requests.Count(pair => pair.AdUnitId == High) == 1, "切换国家或重启重置了冷却与次数.");
        }

        /// <summary>仅开激励上探, 检查到期后常规备货、原单迟到与展示失败隔离.</summary>
        internal static void RewardedOnly()
        {
            using var game = new ProbeGame();
            game.Config.RewardedIds = ["base", "low", "high"];
            game.Config.RewardedBoundaries = [6.856];
            game.Config.RewardedProbe.Enabled = true;
            game.Config.RewardedProbe.ConfirmAscendingFloors = country => country == "JP";
            game.Config.Model = _ => Task.FromResult<double?>(5.6);
            game.Country = "JP";
            game.Start();
            game.Flow.OnAdLoaded(AdFormat.REWARDED, "base");
            foreach (var price in new[] { 8d, 6.5, 5.6 })
                game.Play(AdFormat.REWARDED, "low", price);

            // 首个机会还未到达即满 30 分钟, 常规轮只登记需求. 原高档随后成功时优先交付这份库存.
            game.Clock.AdvanceBy(TimeSpan.FromMinutes(30));
            TestAssert.That(!AdsManager.TryPreloadRewarded() && game.Loader.Requests.Last().AdUnitId == "high", "到期后并发请求低档.");
            game.Flow.OnAdLoaded(AdFormat.REWARDED, "high");
            var results = new List<AdShowResult>();
            TestAssert.That(!AdsManager.TryPreloadInterstitial() && AdsManager.TryShowRewarded("Revive", results.Add),
                "仅开激励时到期未恢复常规需求.");
            var session = game.Presenter.Requests.Last();
            session.OnAdDisplayFailed();
            session.OnRewardReceived();
            session.OnAdClosed();
            game.Clock.AdvanceBy(TimeSpan.Zero);
            TestAssert.That(session.AdUnitId == "high" && results.Single() == AdShowResult.Failed &&
                AdsManager.Statistics.Read(AdFormat.REWARDED).Probe.Result == "Expired" &&
                game.Loader.Requests.Last() == (AdFormat.REWARDED, "low"), "迟到高档未复用、失败后未恢复常规备货或误发奖励.");
        }
    }
}
