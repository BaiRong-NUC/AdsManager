using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>从统一游戏入口推进整轮决策, 仅通过模拟平台交付加载、展示和收益回调.</summary>
    internal static class AdSdkEntryTest
    {
        private static readonly AdFormat[] Formats = [AdFormat.INTER, AdFormat.REWARDED]; // 两个公开入口执行相同的边界用例.

        /// <summary>模拟预测已经完成但主线程尚未采用, 此时 Base 垫播换轮或游戏退出均须废弃旧任务.</summary>
        internal static void AsyncPrediction()
        {
            foreach (var format in Formats)
            {
                using var game = new ProbeGame();
                game.ConfigureBothFormats();
                var units = game.Units(format);
                var predictions = Enumerable.Range(0, 3)
                    .Select(_ => new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
                var calls = 0;
                game.Config.Model = input =>
                {
                    if (input.Format != format)
                        return Task.FromResult<double?>(null);
                    return predictions[calls++].Task;
                };
                game.Start();

                // 两种格式各自先发 Base. 即使预测任务已经返回 P95, 在主线程采用前仍没有正式决策键.
                var first = game.Rows.Single(row => row.Name == "ls_ad_request" && Equals(row.Data["ad_unit_name"], units[0]));
                game.Flow.OnAdLoaded(format, units[0]);
                predictions[0].SetResult(130);
                TestAssert.That(game.MainThread.PendingCount == 1 && game.Loader.Requests.Count == 2 &&
                    !first.Data.ContainsKey("decision_id") && !first.Data.ContainsKey("predicted_value"), "预测前的基准来源错误.");
                var baseline = game.Show(format);
                baseline.OnDisplayed();
                baseline.OnRevenuePaid(0.008, "Test", "exact");
                var paid = game.Rows.Single(row => row.Name == "ad_impression").Data;
                TestAssert.That(!paid.ContainsKey("decision_id") && !paid.ContainsKey("load_decision_id") &&
                    Equals(paid["ad_unique_id"], first.Data["ad_unique_id"]), "未决轮垫播借用了其他决策.");

                // 先关闭换轮, 再让旧结果回到主线程. 旧预测不得发单或给下一轮补写快照.
                game.Country = "JP";
                baseline.OnAdClosed();
                game.MainThread.Advance();
                AssertWaiting(game, 3);
                TestAssert.That(game.Rows.Count(row => row.Name == "ls_ad_decision") == 1 &&
                    game.Rows.Count(row => row.Name == "ls_ad_snapshot") == 1, "已换轮的预测仍然正式选档.");

                // 仅第二轮的 P=7 生效. 等待期间修改国家, 本轮仍须使用预测前冻结的 JP.
                game.Country = "US";
                predictions[1].SetResult(7);
                game.MainThread.Advance();
                var decision = game.Decision(format);
                TestAssert.That(calls == 2 && game.Reads == 3 && game.Loader.Requests.Last() == (format, units[2]) &&
                    Equals(decision["decision_country"], "JP") && Equals(decision["reference_ecpm"], 7d) &&
                    Equals(decision["ecpm_lag_1"], 8d), "异步预测重复读取、选错档或跨轮污染输入.");

                // 第三轮回调已经入队时退出. 重启后只允许新流程处理自己的需求.
                game.Play(format, units[2], 6.5);
                predictions[2].SetResult(130);
                AdsManager.StopSimulation();
                game.Config.Model = _ => Task.FromResult<double?>(6);
                game.Start();
                var count = game.Rows.Count;
                game.MainThread.Advance();
                TestAssert.That(calls == 3 && game.MainThread.PendingCount == 0 && game.Rows.Count == count &&
                    game.Loader.Requests.Last(item => item.Format == format).AdUnitId == units[1], "退出前的预测覆盖了新运行.");
            }
        }

        /// <summary>分别验证常规最高档和最低档的请求预算, 错误加载键和重复终态不得触发退档.</summary>
        internal static void SerialFallback()
        {
            foreach (var high in new[] { true, false })
            {
                using var game = new ProbeGame();
                game.ConfigureBothFormats();
                var price = high ? 130d : 6d;
                game.Config.Model = _ => Task.FromResult<double?>(price);
                game.Start();
                foreach (var format in Formats)
                {
                    var units = game.Units(format);
                    var first = units[high ? 10 : 1];
                    var count = game.Loader.Requests.Count;
                    game.Flow.OnAdLoaded(format, units[0]);
                    game.Flow.OnAdLoadFailed(format, first, loadId: "stale");
                    AssertWaiting(game, count);

                    // 只有正确请求首次明确失败才允许退档. 再次收到旧失败不能消耗第二笔预算.
                    game.Flow.OnAdLoadFailed(format, first, "no fill", errorCode: 204);
                    game.Flow.OnAdLoadFailed(format, first, "duplicate");
                    if (high)
                    {
                        AssertWaiting(game, count + 1);
                        TestAssert.That(game.Loader.Requests.Last() == (format, units[9]), "P95 失败未退至 P85.");
                        game.Flow.OnAdLoadFailed(format, units[9], "no fill", errorCode: 204);
                    }

                    // P5 首次失败或 P85 第二次失败后只可用 Base. 手动备货和定时检查均不能追加梯度.
                    AssertWaiting(game, high ? count + 1 : count);
                    var key = game.Decision(format)["decision_id"];
                    var requests = game.Rows.Where(row => row.Name == "ls_ad_request" && Equals(row.Data["decision_id"], key))
                        .Select(row => row.Data).ToArray();
                    TestAssert.That(requests.Length == (high ? 3 : 2) && !requests[0].ContainsKey("predicted_value") &&
                        requests.Skip(1).All(row => Equals(row["predicted_value"], price)) &&
                        (!high || Equals(requests[2]["load_reason"], "LowerTier")), "退档请求数量、来源或预测价错误.");
                    var session = game.Show(format);
                    TestAssert.That(session.AdUnitId == units[0], "梯度耗尽后未展示 Base.");
                    session.OnDisplayed();
                    session.OnAdClosed();
                }
            }
        }

        /// <summary>验证 Base 垫播后跨轮等待原上探终态, 成功复用原始批次, 失败只执行最新需求.</summary>
        internal static void LateGradient()
        {
            foreach (var format in Formats)
            foreach (var success in new[] { true, false })
            {
                using var game = new ProbeGame();
                game.ConfigureBothFormats();
                var units = game.Units(format);
                game.Config.Model = _ => Task.FromResult<double?>(6);
                game.Start();
                game.Flow.OnAdLoaded(format, units[0]);
                PlayDecline(game, format);
                var high = game.Rows.Last(row => row.Name == "ls_ad_request").Data;
                var count = game.Loader.Requests.Count;
                TestAssert.That(Equals(high["ad_unit_name"], units[2]), "未发起上探 P15.");
                AssertWaiting(game, count);

                // 高档迟迟没有终态, 玩家先看基准. 换轮只补被消耗的基准, 不能同时发出 P5.
                var baseline = game.Show(format);
                var submitted = game.Rows.Last(row => row.Name == "ls_ad_opportunity").Data;
                TestAssert.That(baseline.AdUnitId == units[0] && Equals(submitted["fallback_reason"], "InFlightAtShow"),
                    "高档在途时未记录 Base 垫播.");
                baseline.OnDisplayed();
                baseline.OnAdClosed();
                game.Flow.OnAdLoaded(format, units[0], info: new AdPlatformInfo { ValueUsd = 0.002 });
                var latest = game.Decision(format)["decision_id"];
                AssertWaiting(game, count + 1);
                TestAssert.That(!Equals(latest, high["decision_id"]) && game.Loader.Requests.Last() == (format, units[0]),
                    "旧梯度在途时提前执行了新轮需求.");

                // 旧梯度失败只能解除阻塞, 不能以旧决策再走一遍 ProbeNormal.
                if (!success)
                {
                    game.Flow.OnAdLoadFailed(format, units[2]);
                    var request = game.Rows.Last(row => row.Name == "ls_ad_request").Data;
                    TestAssert.That(game.Loader.Requests.Count == count + 2 && Equals(request["decision_id"], latest) &&
                        Equals(request["ad_unit_name"], units[1]) && Equals(request["load_reason"], "Closed"), "旧失败触发错误退档.");
                    continue;
                }

                // 旧高档估值比新基准高时复用原库存. 迟到的基准收入不能覆盖高档的实际展示序号.
                game.Flow.OnAdLoaded(format, units[2], info: new AdPlatformInfo { ValueUsd = 0.009 });
                AssertWaiting(game, count + 1);
                var reused = game.Show(format);
                reused.OnDisplayed();
                reused.OnRevenuePaid(0.009, "Test", "exact");
                reused.OnAdClosed();
                baseline.OnRevenuePaid(0.0052, "Test", "exact");
                var paid = game.Rows.Single(row => row.Name == "ad_impression" && Equals(row.Data["decision_id"], latest)).Data;
                var stats = AdsManager.Statistics.Read(format);
                TestAssert.That(reused.AdUnitId == units[2] && Equals(paid["load_decision_id"], high["decision_id"]) &&
                    Equals(paid["ad_unique_id"], high["ad_unique_id"]) && stats.RecentShows[0].Source == AdShowSource.ReusedProbe &&
                    Math.Abs(stats.RecentEcpm[0] - 9) < 1e-9 && Math.Abs(stats.RecentEcpm[1] - 5.2) < 1e-9 &&
                    stats.Probe.NormalShows == 0,
                    "复用库存改变了归属、结算顺序或普通展示次数.");
            }
        }

        /// <summary>两份库存都就绪时按有效估值选择, 原首选失效时只能向平台提交另一份一次.</summary>
        internal static void CompareReadyValues()
        {
            // 分别模拟 Base 更高、梯度更高、同价、缺价以及首选在展示时失效.
            (double? Base, double? Tier, int Expired, int Selected, string Reason)[] cases =
            [
                (0.009, 0.005, -1, 0, "HigherBaseValue"),
                (0.005, 0.009, -1, 1, null),
                (0.005, 0.005, -1, 1, null),
                (0.005, null, -1, 1, null),
                (0.009, 0.005, 0, 1, null),
                (0.005, 0.009, 1, 0, "Expired")
            ];
            foreach (var scenario in cases)
            {
                using var game = new ProbeGame();
                game.ConfigureBothFormats();
                game.Config.Model = _ => Task.FromResult<double?>(6);
                if (scenario.Expired >= 0)
                {
                    // 只冻结平台要拒绝的两个单元 ID, 模拟回调无需访问游戏或其运行状态.
                    var interstitial = game.Config.InterstitialIds[scenario.Expired];
                    var rewarded = game.Config.RewardedIds[scenario.Expired];
                    game.IsReady = (format, id) => id != (format == AdFormat.INTER ? interstitial : rewarded);
                }
                game.Start();
                foreach (var format in Formats)
                {
                    // 先交付两份加载结果, 复核失败只能发生在玩家实际请求展示时.
                    var units = game.Units(format);
                    game.Flow.OnAdLoaded(format, units[0], info: new AdPlatformInfo { ValueUsd = scenario.Base });
                    game.Flow.OnAdLoaded(format, units[1], info: new AdPlatformInfo { ValueUsd = scenario.Tier });
                    var session = game.Show(format);
                    var submitted = game.Rows.Last(row => row.Name == "ls_ad_opportunity").Data;
                    TestAssert.That(session.AdUnitId == units[scenario.Selected] &&
                        Equals(submitted.GetValueOrDefault("fallback_reason"), scenario.Reason), "估值比较、复核或兜底原因错误.");
                    session.OnDisplayed();
                    session.OnAdClosed();

                    // 当 Base 只因估值高而胜出时, 下一次可消费保留的梯度, 不应为同档重新发单.
                    if (scenario.Reason != "HigherBaseValue")
                        continue;
                    var reused = game.Show(format);
                    TestAssert.That(reused.AdUnitId == units[1] && game.Loader.Requests.Count(item =>
                        item.Format == format && item.AdUnitId == units[1]) == 1, "选择高价 Base 后丢弃了原梯度.");
                    reused.OnDisplayed();
                    reused.OnAdClosed();
                }
            }
        }

        /// <summary>两个格式同时累计额度, 跨 UTC 日、跨重启检查冷却和滚动窗口的毫秒边界.</summary>
        internal static void RollingLimits()
        {
            using var game = new ProbeGame();
            game.ConfigureBothFormats();
            game.Config.Model = _ => Task.FromResult<double?>(6);
            game.Start();
            foreach (var format in Formats)
                game.Flow.OnAdLoaded(format, game.Units(format)[0]);

            // 首次发单即计一次. 先跨过午夜, 距发单还差 1 毫秒满 30 分钟时仍须拦截.
            VerifyWindow(game, "PriceDecay", 0);
            var start = AdsManager.Statistics.Read(AdFormat.INTER).Probe.Starts.Single();
            var tick = TimeSpan.FromMilliseconds(1);
            game.Clock.AdvanceBy(TimeSpan.FromMinutes(30) - tick);
            VerifyWindow(game, "Cooldown", 1);

            // 恰满 30 分钟时两个格式可分别上探. 此后仅两次普通展示即使过了冷却也不能发单.
            game.Clock.AdvanceBy(tick);
            VerifyWindow(game, "PriceDecay", 1);
            game.Clock.AdvanceBy(TimeSpan.FromMinutes(30));
            foreach (var format in Formats)
            {
                var units = game.Units(format);
                game.Play(format, units[1], 8);
                game.Play(format, units[1], 6.5);
                var second = game.Decision(format);
                TestAssert.That(Equals(second["normal_shows_since_probe"], 2L) && Equals(second["is_probe"], 0L),
                    "恢复不足三次普通展示时提前上探.");
                game.Play(format, units[1], 5.6);
                TestAssert.That(Equals(game.Decision(format)["is_probe"], 1L), "第三次普通展示后未恢复上探.");
                game.Play(format, units[2], 9);
            }

            // 正常刷新后重启同一安装. 首笔发单仍在滚动窗口内, 当天跨日或重启均不得归零.
            AdsManager.FlushTracking();
            AdsManager.StopSimulation();
            game.Start();
            foreach (var format in Formats)
                game.Flow.OnAdLoaded(format, game.Units(format)[0]);
            game.Clock.AdvanceBy(TimeSpan.FromHours(23) - tick);
            VerifyWindow(game, "DailyLimit", 3);

            // 时钟再前进 1 毫秒, 恰好只释放最早一次额度. 两种格式都保留第二、第三次真实发单.
            game.Clock.AdvanceBy(tick);
            VerifyWindow(game, "PriceDecay", 2);
            foreach (var format in Formats)
            {
                var starts = AdsManager.Statistics.Read(format).Probe.Starts;
                TestAssert.That(starts.SequenceEqual([start + 1800000, start + 3600000, start + 86400000]),
                    $"滚动 24 小时释放了错误的额度, format={format}.");
            }
        }

        /// <summary>在同一个时刻为两种格式提交连跌序列, 核对发单前的额度并结束被允许的上探.</summary>
        /// <param name="game">本地安装.</param>
        /// <param name="reason">预期选档或拦截原因.</param>
        /// <param name="previous">发出本轮请求前仍在滚动窗口中的次数.</param>
        private static void VerifyWindow(ProbeGame game, string reason, long previous)
        {
            foreach (var format in Formats)
            {
                PlayDecline(game, format);
                var decision = game.Decision(format);
                var request = game.Rows.Last(row => row.Name == "ls_ad_request").Data;
                var allowed = reason == "PriceDecay";
                TestAssert.That(Equals(decision["selection_reason"], reason) && Equals(decision["probe_count_24h"], previous) &&
                    Equals(request["actual_tier"], allowed ? 3L : 2L) && Equals(request["decision_id"], decision["decision_id"]),
                    $"频控边界选档错误, format={format}, expected={reason}, actual={decision["selection_reason"]}.");

                // 只有 H 发单才改变额度, 关闭后归零的是恢复所需的普通展示次数.
                if (!allowed)
                    continue;
                var probe = AdsManager.Statistics.Read(format).Probe;
                TestAssert.That(probe.Pending && probe.Starts.Count == previous + 1 && Equals(request["request_time_ms"], probe.LastStart),
                    "上探未按实际发单时刻登记一次.");
                game.Play(format, game.Units(format)[2], 9);
                TestAssert.That(AdsManager.Statistics.Read(format).Probe.NormalShows == 0, "上探展示被算作普通展示.");
            }
        }

        /// <summary>按平台回调时序验证两种格式的确认、关闭和收益, 防止失败机会在远端形成虚假实收.</summary>
        internal static void RevenueOrder()
        {
            foreach (var format in Formats)
            foreach (var end in new[] { "failed", "closed", "displayed", "displayedThenFailed" })
            {
                using var game = new ProbeGame();
                game.ConfigureBothFormats();
                game.Start();
                var closes = 0;
                var results = new List<AdShowResult>();
                game.Flow.OnAdLoaded(format, game.Units(format)[0]);
                var session = game.Show(format, results.Add, () => closes++);

                // 无效金额不能占用去重资格. 部分平台在展示确认前先回报真实零收入, 只允许暂存第一笔.
                session.OnRevenuePaid(double.NaN, "Test", "exact");
                session.OnRevenuePaid(-1, "Test", "exact");
                if (end is "displayed" or "failed")
                {
                    session.OnRevenuePaid(0, "First", "exact");
                    session.OnRevenuePaid(1, "Duplicate", "exact");
                    TestAssert.That(game.Rows.All(row => row.Name != "ad_impression") && AdsManager.Statistics.Read(format).Paid == 0,
                        "展示确认前已经对外计收.");
                    game.Clock.AdvanceBy(TimeSpan.FromMilliseconds(50));
                }

                // 确认后再失败仍允许原会话结算. 未确认就关闭或失败的会话必须丢弃暂存值和迟到收入.
                var displayed = end is "displayed" or "displayedThenFailed";
                if (displayed)
                {
                    session.OnDisplayed();
                    session.OnDisplayed();
                }
                if (end is "failed" or "displayedThenFailed")
                    session.OnAdDisplayFailed(123, "display failed");
                session.OnAdClosed();
                session.OnRewardReceived();
                session.OnDisplayed();
                session.OnRevenuePaid(0.0052, "Late", "exact");
                session.OnRevenuePaid(1, "Duplicate", "exact");

                // 结束通知、奖励、远程实收与本地历史各按自己的回调判断, 重复或迟到通知不得复活会话.
                var paid = game.Rows.Where(row => row.Name == "ad_impression").ToArray();
                var stats = AdsManager.Statistics.Read(format);
                var expected = end == "displayed" ? AdShowResult.Dismissed : AdShowResult.Failed;
                var notified = format == AdFormat.INTER ? closes == 1 && results.Count == 0 : closes == 0 && results.Single() == expected;
                TestAssert.That(notified && paid.Length == (displayed ? 1 : 0) &&
                    stats.Paid == paid.Length && stats.SessionDisplayed == paid.Length, $"实收与确认展示不一致, format={format}, end={end}.");
                // 主动落盘后直接检查存档, 防止未确认的会话占用后续收益匹配容量.
                AdsManager.FlushTracking();
                var stored = game.Config.Tracking.StatisticsStore.Load(format);
                TestAssert.That(stored.Shows.Count == paid.Length, "终态保留了无效的展示关联.");
                if (displayed)
                {
                    var early = end == "displayed";
                    TestAssert.That(Equals(paid[0].Data["value"], early ? 0d : 0.0052) &&
                        Equals(paid[0].Data["ad_source"], early ? "First" : "Late"), "重复回调替换了首笔有效收入.");
                    var show = stored.RecentShows.Single();
                    TestAssert.That(show.DisplayedUtcMs - show.RevenueUtcMs == (early ? 50 : 0), "早到收益丢失了原始到账时间.");
                }
            }
        }

        /// <summary>在两个公开预加载入口重复备货并回到前台, 检查原有请求数.</summary>
        /// <param name="game">仍持有在途请求或已耗尽梯度预算的游戏.</param>
        /// <param name="count">本次操作前应有的实际发单总数.</param>
        private static void AssertWaiting(ProbeGame game, int count)
        {
            game.Clock.AdvanceBy(TimeSpan.FromSeconds(10));
            game.Flow.OnForeground();
            TestAssert.That(!AdsManager.TryPreloadInterstitial() && !AdsManager.TryPreloadRewarded() &&
                game.Loader.Requests.Count == count, "等待期间出现额外发单.");
        }

        /// <summary>通过三次正常展示构造足以触发上探的同格式价格序列.</summary>
        /// <param name="game">模型固定预测 P5 的游戏.</param>
        /// <param name="format">本次累计普通展示的格式.</param>
        private static void PlayDecline(ProbeGame game, AdFormat format)
        {
            foreach (var ecpm in new[] { 8d, 6.5, 5.6 })
                game.Play(format, game.Units(format)[1], ecpm);
        }
    }
}
