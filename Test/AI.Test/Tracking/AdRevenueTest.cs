using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Analytics;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>在本地验证全屏、Banner 和旧存档的统一收入路径, 每一端只接收本端允许的实收.</summary>
    internal static class AdRevenueTest
    {
        /// <summary>复现同一进程连续收入导致的阈值重复累计, 并覆盖跨启动的存档和金额格式.</summary>
        internal static void ThresholdAndRestart()
        {
            // 前两次相加越过阈值, 第三笔需要从 0 重新累计. 使用原游戏未满阈值的持久化键.
            var store = new MemoryKeyValueStore();
            var first = new AdRevenueAccumulator(store, "tmp_value");
            TestAssert.That(first.Add(0.006) == null && first.Add(0.005).Equals(0.011) &&
                store.GetString("tmp_value") == "0" && first.Add(0.002) == null,
                "阈值触发后未同时重置内存和存档.");

            // 重启后只从余额续算. 旧版本使用逗号小数的余额也必须按小数恢复.
            var second = new AdRevenueAccumulator(store, "tmp_value");
            TestAssert.That(second.Add(0.008).Equals(0.010), "重新启动重复计入已报告的历史金额.");
            store.SetString("tmp_value", "0,004");
            var migrated = new AdRevenueAccumulator(store, "tmp_value");
            TestAssert.That(migrated.Add(double.PositiveInfinity) == null && migrated.Add(-1) == null &&
                migrated.Add(0.006).Equals(0.01), "旧存档金额恢复错误或非法回调污染了累计值.");
        }

        /// <summary>验证标准收益和旧版收入共用同一次归属, 全屏与 Banner 共享一份阈值余额.</summary>
        internal static void RevenueOutputs()
        {
            // 从实际出口装配入口开始. 本地替身只记录内存事件, 测试自己决定两个平台何时就绪.
            var config = new AdsConfig { Revenue = new AdRevenueConfig() };
            var firebase = new SimulatedFirebasePlatform();
            var attribution = new SimulatedAttributionPlatform();
            var store = new MemoryKeyValueStore();
            var states = new Queue<AdSdkState>();
            states.Enqueue(State(false, true));
            states.Enqueue(State(true, false));
            states.Enqueue(State(true, true));
            var output = AdTrackingFactory.CreateOutput(config, firebase, attribution, store, states.Peek, out _);
            var banner = (IBannerRevenueSink)output;
            var tracker = new AdTracker(output);

            // 首笔只有 Adjust 就绪, Firebase 后续成功时不能补发. 下一笔仅 Firebase 就绪.
            banner.TrackBannerRevenue("bn", "bar", "BnNet", 0.03);
            states.Dequeue();
            tracker.Track(AdEventType.RevenuePaid, AdFormat.INTER, Income(0.006));
            states.Dequeue();
            banner.TrackBannerRevenue("bn", "bar", "BnNet", 0.005);
            tracker.Track(AdEventType.RevenuePaid, AdFormat.REWARDED, Income(0.002));
            tracker.Track(AdEventType.RevenuePaid, AdFormat.REWARDED, Income(0));

            // 未归属或被过滤时, 两个平台均不得收到新收入或改变余额.
            tracker.Track(AdEventType.RevenueUnmatched, AdFormat.INTER, Income(0.1));
            config.Tracking.CanSend = () => false;
            banner.TrackBannerRevenue("bn", "bar", "BnNet", 0.1);
            var totals = firebase.Events.Where(item => item.Name == "Total_Ads_Revenue_001").ToArray();
            var taichi = firebase.Events.Where(item => item.Name == "Ad_Impression_Revenue").ToArray();
            var impressions = firebase.Events.Where(item => item.Name == "ad_impression").ToArray();
            TestAssert.That(impressions.Length == 4 && taichi.Length == 4 && totals.Length == 1 &&
                totals[0].Parameters["value"].Equals(0.011) && store.GetString("tmp_value") == "0.002",
                "标准收益、Taichi 或全屏与 Banner 共享余额错误.");
            TestAssert.That(impressions[0].Parameters["ad_unique_id"].Equals("load") &&
                impressions[0].Parameters["flag"].Equals("daily") && !taichi[0].Parameters.ContainsKey("flag") &&
                taichi[2].Parameters["reward_type"].Equals("coin") && taichi[1].Parameters["ad_format"].Equals("BANNER"),
                "旧收入字段和标准点位关联键混用.");
            TestAssert.That(attribution.Revenues.Count == 3 && attribution.Revenues[0].Usd.Equals(0.03) &&
                attribution.Revenues[1].Placement == "bar" && attribution.Revenues[2].Unit == "unit",
                "归因收入未按独立就绪条件、真实单元和版位转交.");

            // 自定义出口独占广告事件. 即便选择了旧收入配置也不创建旁路上报.
            config.Tracking.CanSend = () => true;
            config.Tracking.Sink = new RecordingAdEventSink();
            var custom = AdTrackingFactory.CreateOutput(config, firebase, attribution, store, states.Peek, out _);
            TestAssert.That(ReferenceEquals(config.Tracking.Sink, custom), "自定义出口未替换默认收入映射.");
        }

        /// <summary>从默认出口逐笔回放七点位和两种补充收入, 客户端日志只记录实际返回的调用及安全关联键.</summary>
        internal static void LocalAdReceipts()
        {
            // 使用本地平台和内存余额, 仅组装出口. 先在明细关闭时调用, 避免正式包额外打印调试记录.
            var config = new AdsConfig { Revenue = new AdRevenueConfig() };
            var firebase = new SimulatedFirebasePlatform();
            var attribution = new SimulatedAttributionPlatform();
            var store = new MemoryKeyValueStore();
            var original = Console.Out;
            using var capture = new StringWriter();
            try
            {
                Console.SetOut(capture);
                AdTrackingFactory.CreateOutput(config, firebase, attribution, store, () => State(true, true), out var normal);
                normal.LogEvent("ls_ad_request");
                TestAssert.That(firebase.Events.Count == 1 && capture.ToString().Length == 0,
                    "关闭本地明细后仍打印调用日志或漏发事件.");
                firebase.Events.Clear();

                // 开启明细后模拟未就绪、拒绝及与广告无关的事件. 三种情况均不能产生广告调用证据.
                config.Tracking.LocalFiles = true;
                var states = new Queue<AdSdkState>();
                states.Enqueue(State(false, true));
                states.Enqueue(State(true, true));
                var sink = AdTrackingFactory.CreateOutput(config, firebase, attribution, store, states.Peek, out var reporter);
                reporter.LogEvent("ls_ad_load");
                states.Dequeue();
                config.Tracking.CanSend = () => false;
                reporter.LogEvent("ls_ad_opportunity");
                config.Tracking.CanSend = () => true;
                reporter.LogEvent("game_event");
                TestAssert.That(firebase.Events.Count == 1 && capture.ToString().Length == 0,
                    "未受理的调用或游戏业务事件进入了广告核对日志.");
                firebase.Events.Clear();

                // 同一轮决策派生摘要和快照, 库存真实发单并加载. 展示失败额外触发失败点位.
                var tracker = new AdTracker(sink);
                var data = new AdEventData
                {
                    DecisionId = tracker.NewDecisionId(),
                    LoadId = tracker.NewLoadId(),
                    ShowId = tracker.NewShowId(),
                    AdUnitId = "private-ad-unit",
                    Placement = "private-placement"
                };
                tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER, data);
                tracker.Track(AdEventType.LoadRequested, AdFormat.INTER, data);
                tracker.Track(AdEventType.LoadSucceeded, AdFormat.INTER, data);
                tracker.Track(AdEventType.ShowFailed, AdFormat.INTER, data);

                // 另一笔激励与 Banner 的实收分别不足一美分, 合计越过阈值后只打印一次累计事件.
                var paid = Income(0.006);
                paid.LoadId = tracker.NewLoadId();
                paid.ShowId = tracker.NewShowId();
                paid.RevenueId = tracker.NewRevenueId();
                tracker.Track(AdEventType.RevenuePaid, AdFormat.REWARDED, paid);
                ((IBannerRevenueSink)sink).TrackBannerRevenue("bn", "private-banner", "test", 0.005);

                // 从真实 AdsLog 格式检查触发次数和关联键. 记录日志本身不得增加平台调用或暴露业务字段.
                var lines = capture.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                TestAssert.That(firebase.Events.Count == 11 && lines.Length == firebase.Events.Count &&
                    firebase.Events.Select((item, index) => lines[index].Contains("event=" + item.Name + ",")).All(found => found),
                    "客户端调用与广告接收记录没有逐条对应.");
                TestAssert.That(lines[0].Contains("decision_id=" + data.DecisionId) &&
                    lines[1].Contains("decision_id=" + data.DecisionId) && lines[2].Contains("ad_unique_id=" + data.LoadId) &&
                    lines[5].Contains("event_id=" + tracker.SessionId + "-E4") && lines[6].Contains("revenue_id=" + paid.RevenueId) &&
                    lines[8].Contains("ad_format=BANNER") && lines[10].Contains("event=Total_Ads_Revenue_001,") &&
                    lines.All(line => !line.Contains("private-") && !line.Contains("value=")),
                    "日志缺少关联键、混淆收入事件或记录了原始业务参数.");
            }
            finally
            {
                // 测试入口串行执行, 任何断言失败也要恢复后续用例的正常日志出口.
                Console.SetOut(original);
            }
        }

        /// <summary>构造仅与本测试相关的就绪状态.</summary>
        /// <param name="firebase">是否允许 Firebase 事件.</param>
        /// <param name="adjust">是否允许 Adjust 收入.</param>
        /// <returns>测试用环境快照.</returns>
        private static AdSdkState State(bool firebase, bool adjust) => new AdSdkState(firebase, false, adjust, true,
            "US", AdConsentFlowGeography.Other, AdAppTrackingStatus.Unknown, null, null, null, null);

        /// <summary>构造原展示上下文, 模拟同一条已归属收入进入标准和兼容出口.</summary>
        /// <param name="usd">单次实收美元值.</param>
        /// <returns>携带原展示和加载标识的收入数据.</returns>
        private static AdEventData Income(double usd) => new AdEventData
        {
            AdUnitId = "unit",
            LoadId = "load",
            Network = "Test",
            Placement = "entry",
            RevenueUsd = usd,
            ShowContext = new AdShowContext { Flag = "daily", RewardType = "coin" }
        };
    }
}
