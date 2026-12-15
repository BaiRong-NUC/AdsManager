using System.Collections.Generic;
using System.Linq;
using LSFramework.Ads.Adapters.Runtime.Tracking.Firebase;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Samples;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    internal static class FirebaseMappingTest
    {
        /// <summary>仅在内存截获 Firebase 参数, 不初始化 SDK 或调用外部服务.</summary>
        internal static void VerifyExport()
        {
            // 填满环境字段并配置不同底价, 核对展开后的参数数量与类型.
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Data)>();
            var adapter = new FirebaseEventSink((name, data) => rows.Add((name, data)));
            var config = new AdFlowConfig(new[] { "base", "target" })
            {
                Samples = new AdSampleSource
                {
                    FloorUsd = (_, id) => id == "base" ? 0 : null,
                    Player = () => new AdPlayerSnapshot
                    {
                        CurrentLevel = 8, TotalPlayTime = 900, TodayPlayTime = 60, ActiveDays = 2,
                        IsPayer = true, TotalPurchaseUsd = 1.25, PurchaseCount = 1, DaysSinceLastPurchase = 0,
                        SessionCount = 4, AcquisitionChannel = "organic"
                    },
                    Environment = () => new AdEnvironment
                    {
                        AppVersion = "1", Platform = "test", Country = "US", DeviceBrand = "brand", DeviceModel = "model",
                        OsVersion = "1", DevicePerformance = "low", NetworkType = "wifi", InstallDays = 2,
                        PlayerSegment = "new", StrategyVersion = "rule", ModelVersion = "v1", ConfigVersion = "one",
                        ExperimentGroup = "control", IsTest = true
                    }
                }
            };
            var presenter = new RecordingAdPresenter();
            using var flow = new AdFlow(config, new RecordingAdLoader(), presenter, (_, _) => true,
                TestPrices.First, tracker: new AdTracker(adapter));

            // 预测前和采用时各有一份样本, 每份两条候选, 主事件本身只出现一次.
            var decisionId = rows.Single(row => row.Name == "ls_ad_event").Data["event_id"];
            TestAssert.That(rows.Count == 11 && rows.Skip(1).All(row => Equals(row.Data["source_event_id"], decisionId)),
                "拆分事件缺少主事件关联.");
            // 对照预测前和采用时的快照, 当天付费的间隔必须保留为零.
            var players = rows.Where(row => row.Name == "ls_ad_player").Select(row => row.Data).ToArray();
            TestAssert.That(players.Select(row => row["sample_kind"]).SequenceEqual(new[] { "prediction", "current" })
                && players.All(row => Equals(row["current_level"], 8L) && Equals(row["total_play_time_sec"], 900L)
                    && Equals(row["today_play_time_sec"], 60L) && Equals(row["active_days"], 2L)
                    && Equals(row["is_payer"], 1L) && Equals(row["total_purchase_usd"], 1.25)
                    && Equals(row["purchase_count"], 1L) && Equals(row["days_since_last_purchase"], 0L)
                    && Equals(row["session_count"], 4L) && Equals(row["acquisition_channel"], "organic")),
                "玩家快照字段或时点不一致.");
            var tiers = rows.Where(row => row.Name == "ls_ad_candidate").ToArray();
            TestAssert.That(tiers.Length == 4 && tiers.Count(row => row.Data.ContainsKey("floor_usd")) == 2,
                "未知底价与真实零底价未区分.");

            // 加载和展示都展开候选, 收益必须仅保存在原始主事件.
            // 加载时读取异常, 随后展示时撤销授权, 均不能沿用先前玩家数据.
            config.Samples.Player = () => throw new System.InvalidOperationException("模拟玩家统计不可用.");
            flow.PreloadOnSdkReady();
            config.Samples.Player = () => null;
            flow.OnAdLoaded(AdFormat.REWARDED, "base");
            flow.TryShowRewarded("test", null);
            presenter.Requests.Single().OnDisplayed();
            presenter.Requests.Single().OnRevenuePaid(0.01, "network", "exact");
            TestAssert.That(rows.Count(row => row.Name == "ls_ad_player") == 2, "错误复用玩家数据.");
            TestAssert.That(rows.Single(row => row.Data.ContainsKey("revenue_usd")).Name == "ls_ad_event",
                "收入被重复展开或缺失.");
            TestAssert.That(rows.Select(row => row.Data["event_id"]).Distinct().Count() == rows.Count
                && rows.All(row => row.Data.Count <= 25 && row.Data.Values.All(value => value is long or string or double)),
                "事件 ID 冲突、参数超限或参数类型不受支持.");
        }
    }
}
