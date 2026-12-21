using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Probing;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Inventory.Loading;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Statistics;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    internal static class AdProbePolicyTest
    {
        private const long Start = 20000L * 86400000 - 1000; // UTC 日界前一秒, 用于跨日检查.

        /// <summary>用真实展示和收益事件填充同格式窗口, 返回最后一笔确认展示的键.</summary>
        /// <param name="tracker">当前运行的采集器.</param>
        /// <param name="format">需要建立历史的广告格式.</param>
        /// <param name="prices">按展示顺序排列的美元 eCPM, 空值代表仍待结算.</param>
        /// <returns>最新的展示键, 供正常关闭时核对.</returns>
        internal static string Record(AdTracker tracker, AdFormat format, params double?[] prices)
        {
            string id = null;
            foreach (var price in prices)
            {
                // 先提交和确认, 再按可见价格决定是否结算, 使缺失收益保留原展示位置.
                id = tracker.NewShowId();
                var data = new AdEventData { ShowId = id, ShowSource = AdShowSource.Normal };
                tracker.Track(AdEventType.ShowSubmitted, format, data);
                tracker.Track(AdEventType.ShowSucceeded, format, data);
                if (!price.HasValue)
                    continue;
                data.RevenueId = tracker.NewRevenueId();
                data.RevenueUsd = price / 1000;
                tracker.Track(AdEventType.RevenuePaid, format, data);
            }
            return id;
        }

        /// <summary>验证连跌规则、等值分界、提档上限、过期与排除非普通展示.</summary>
        internal static void Candidate()
        {
            var units = new AdUnitConfig(AdFormat.INTER, ["base", "P5", "P15", "P25"], [6.856, 10.1298]);
            var clock = new StrongBox<long>(Start);
            using var stats = new AdStatisticsSink(utcNow: () => clock.Value);
            var tracker = new AdTracker(() => clock.Value, stats);
            var id = Record(tracker, AdFormat.INTER, 8, 6.5, 5.6);
            var history = stats.Read(AdFormat.INTER);
            var summary = new AdDecisionSummary { ReferenceEcpm = 6, NormalTier = units.TierFor(6) };

            // 首次启动、未确认关闭和错误展示键都不能借用已保存的三笔记录.
            TestAssert.That(AdProbePolicy.Evaluate(units, history, null, summary, clock.Value) == "NoHistory" &&
                AdProbePolicy.Evaluate(units, history, "other", summary, clock.Value) == "InvalidHistory", "触发时机错误.");
            TestAssert.That(AdProbePolicy.Evaluate(units, history, id, summary, clock.Value) == null && summary.NormalTier == (AdTier)2 &&
                summary.ProbeTier == (AdTier)3 && summary.ProbeEcpm.Equals(7d) && summary.ProbeMultiplier.Equals(1.25d) &&
                summary.ReferenceEcpm.Equals(6d) && summary.DeclineCount == 2 && summary.ProbeCount24H == 0,
                "提档时重写了预测价或未按 5.6 乘 1.25 选择 P15.");

            // 历史时长包含 30 分钟整, 有效机会则右侧开区间. 同毫秒的展示使用递增序号.
            clock.Value += 1800000;
            TestAssert.That(AdProbePolicy.Evaluate(units, history, id, summary, clock.Value) == null &&
                AdProbePolicy.InWindow(Start, clock.Value - 1) && !AdProbePolicy.InWindow(Start, clock.Value) && !AdProbePolicy.InWindow(Start, Start - 1),
                "历史窗口或上探有效期边界错误.");
            clock.Value++;
            TestAssert.That(AdProbePolicy.Evaluate(units, history, id, summary, clock.Value) == "OutsideWindow", "异步预测跨过窗口后仍上探.");

            // 复用上探库存、缺失结算和价格不满足条件时均走常规路径.
            foreach (var source in new[] { AdShowSource.Probe, AdShowSource.ProbeNormal, AdShowSource.ProbeFallback,
                         AdShowSource.ReusedProbe, AdShowSource.Unknown })
            {
                var record = history.Confirmed[1];
                record.Source = source;
                history.Confirmed[1] = record;
                TestAssert.That(AdProbePolicy.Evaluate(units, history, id, summary, Start) == "NeedNormalShows", "错误计入非普通展示.");
            }
            foreach (var (prices, prediction, reason) in new (double?[], double, string)[]
            {
                ([8, null, 5.6], 6, "PendingRevenue"), ([8, 7, 0], 6, "InvalidPrice"), ([8, 6, 6], 6, "NoDecay"),
                ([8, 7, 6.6], 6, "NoDecay"), ([8, 6.5, 5.6], 7, "SameTier"), ([8, 6.5, 5.6], 11, "TopTier"),
                ([8, 6, 4], 7, "BelowNormal")
            })
            {
                id = Record(tracker, AdFormat.INTER, prices);
                var decision = new AdDecisionSummary { ReferenceEcpm = prediction, NormalTier = units.TierFor(prediction) };
                TestAssert.That(AdProbePolicy.Evaluate(units, stats.Read(AdFormat.INTER), id, decision, clock.Value) == reason &&
                    decision.ReferenceEcpm.Equals(prediction) && decision.NormalTier == units.TierFor(prediction),
                    $"跳过上探原因错误, expected={reason}.");
            }

            // 恰好下降 20%, 判定价一度跨越多个窄分界, 仍只允许升一档.
            var narrow = new AdUnitConfig(AdFormat.REWARDED, ["base", "one", "two", "three"], [9, 10]);
            id = Record(tracker, AdFormat.REWARDED, 10, 9, 8);
            TestAssert.That(AdProbePolicy.Evaluate(narrow, stats.Read(AdFormat.REWARDED), id, summary, clock.Value) == null &&
                summary.ProbeEcpm.Equals(10d) && summary.ProbeTier == (AdTier)3, "临界跌幅未命中或跨越多档.");
        }

        /// <summary>同一安装跨日、切换国家并经过三个窗口后, 只在满 24 小时释放最早的额度.</summary>
        internal static void RollingLimit()
        {
            var clock = new StrongBox<long>(Start);
            using var stats = new AdStatisticsSink(utcNow: () => clock.Value);
            var tracker = new AdTracker(() => clock.Value, stats);
            IAdProbeLedger ledger = stats;
            foreach (var country in new[] { "US", "JP", "US" })
            {
                // 每次都获得新的合法三笔展示. 重复发单和不匹配的旧结束通知必须被忽略.
                var show = Record(tracker, AdFormat.INTER, 8, 6.5, 5.6);
                var id = tracker.NewDecisionId();
                TestAssert.That(ledger.TryStart(AdFormat.INTER, id, show, clock.Value) && !ledger.TryStart(AdFormat.INTER, id, show, clock.Value),
                    $"发单频次或重复登记错误, country={country}.");
                ledger.Finish(AdFormat.INTER, "other", "Expired");
                TestAssert.That(stats.Read(AdFormat.INTER).Probe.Pending, "旧回调结束了新一轮.");
                ledger.Finish(AdFormat.INTER, id, "Fallback");

                // 完成后计时与普通展示为两个独立条件. 至少 30 分钟且满三笔后才可再次登记.
                var state = stats.Read(AdFormat.INTER).Probe;
                TestAssert.That(state.Restriction(clock.Value - 1) == "InvalidHistory" && state.Restriction(clock.Value + 1799999) == "Cooldown" &&
                    !state.Pending && state.NormalShows == 0, "时钟倒退、冷却或恢复起点错误.");
                clock.Value += 1800000;
            }

            // 首次发单发生在前一 UTC 日, 仍计入最近 24 小时. 激励的计数独立.
            Record(tracker, AdFormat.INTER, 8, 6.5, 5.6);
            var history = stats.Read(AdFormat.INTER).Probe;
            var summary = new AdDecisionSummary();
            history.Describe(clock.Value, summary);
            TestAssert.That(summary.ProbeCount24H == 3 && summary.NormalShowsSinceProbe == 3 && summary.SecondsSinceProbe == 1800 &&
                history.Restriction(Start + 86399999) == "DailyLimit" && history.Restriction(Start + 86400000) == null &&
                stats.Read(AdFormat.REWARDED).Probe.LastStart == null, "跨日、滚动窗口或格式隔离错误.");
        }

        /// <summary>反读首版统计文件, 检查平台调用前的登记、异常退出恢复及损坏隔离.</summary>
        internal static void Restart()
        {
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "INTER.json");
            var store = new AdStatisticsFileStore(directory.FullName);
            var clock = new StrongBox<long>(Start);
            try
            {
                // 模拟进程在上探加载后立即结束, 再次启动只恢复额度, 从原序号之后积累展示.
                using (var stats = new AdStatisticsSink(store, () => clock.Value))
                {
                    var tracker = new AdTracker(() => clock.Value, stats);
                    var show = Record(tracker, AdFormat.INTER, 8, 6.5, 5.6);
                    TestAssert.That(((IAdProbeLedger)stats).TryStart(AdFormat.INTER, "registered", show, clock.Value) &&
                        store.Load(AdFormat.INTER).Probe.Pending, "真实发单前没有立即保存额度.");
                }
                clock.Value += 1800000;
                using (var recovered = new AdStatisticsSink(store, () => clock.Value))
                {
                    var state = recovered.Read(AdFormat.INTER).Probe;
                    TestAssert.That(state.Result == "Interrupted" && state.EndOrder == 3 && state.LastStart == Start &&
                        state.Restriction(clock.Value) == "NeedNormalShows", "异常退出后遗漏次数或沿用了旧展示.");
                }

                // 破坏发单时间但保留正常价格窗口. 再次启动须隔离频次, 不影响已有推理历史.
                var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                json["Probe"]!["Starts"] = new JsonArray(10L, 9L);
                File.WriteAllText(path, json.ToJsonString());
                using var broken = new AdStatisticsSink(store, () => clock.Value);
                var snapshot = broken.Read(AdFormat.INTER);
                TestAssert.That(json["Version"]!.GetValue<int>() == 1 && snapshot.Paid == 3 &&
                    snapshot.Probe.Restriction(clock.Value) == "InvalidHistory" && snapshot.Probe.Restriction(clock.Value + 86400000) == null,
                    "频控记录损坏时未隔离或错误清空了价格历史.");
            }
            finally
            {
                // 仅清理用例写出的插屏文件及临时目录.
                File.Delete(path);
                directory.Delete();
            }
        }

        /// <summary>模拟存盘失败和平台同步异常, 验证取得加载权与发单登记的准确先后关系.</summary>
        internal static void RequestGate()
        {
            var clock = new StrongBox<long>(Start);
            var store = new MemoryStatisticsStore();
            using var stats = new AdStatisticsSink(store, () => clock.Value);
            var events = new RecordingAdEventSink();
            var tracker = new AdTracker(() => clock.Value, stats, events);
            var id = tracker.NewDecisionId();
            var show = Record(tracker, AdFormat.REWARDED, 8, 6.5, 5.6);
            var inventory = new AdInventory();
            var unit = inventory.GetOrCreate(AdFormat.REWARDED, "probe");
            var platform = new RecordingAdLoader();
            var loader = new AdPreloader(inventory, platform, tracker);
            var plan = new AdLoadPlan(AdLoadReason.Closed);
            IAdProbeLedger ledger = stats;
            Func<long, bool> start = time => ledger.TryStart(AdFormat.REWARDED, id, show, time);

            // 先模拟库存已在途, 随后存储拒绝写入, 两次都不能生成真实请求或增加失败计数.
            unit.TryBeginLoad();
            TestAssert.That(!loader.TryPreload(unit, plan, null, start) && store.Saved == null, "未取得加载权时登记了额度.");
            unit.CancelBeforeLoad();
            store.Fail = true;
            TestAssert.That(!loader.TryPreload(unit, plan, null, start) && unit.State == AdUnitInventoryState.Idle &&
                unit.ConsecutiveFailures == 0 && stats.Read(AdFormat.REWARDED).Probe.LastStart == null, "存储失败仍占用加载权或额度.");

            // 真实进入平台后同步抛错. 回调前必须已保存相同发单时间, 此次仍占一次额度.
            store.Fail = false;
            platform.OnRequest = (_, _) =>
            {
                TestAssert.That(store.Saved?.Probe.LastStart == clock.Value, "进入平台时发单尚未保存.");
                throw new IOException("模拟加载中断.");
            };
            try
            {
                loader.TryPreload(unit, plan, null, start);
            }
            catch (IOException)
            {
                // 预期异常由上层维护入口处理, 此处核对异常发生前后的库存与次数.
                TestAssert.That(!loader.TryPreload(unit, plan, null, start) && platform.Requests.Count == 1 &&
                    events.Events.Single(row => row.EventType == AdEventType.LoadRequested).TimestampUtc == clock.Value &&
                    stats.Read(AdFormat.REWARDED).Probe.Starts.Count == 1 && unit.ConsecutiveFailures == 1,
                    "同步异常后重复发单或丢失次数.");
                return;
            }
            throw new InvalidOperationException("预期的模拟平台异常没有发生.");
        }
    }
}
