using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Tracking
{
    /// <summary>独立验证采集框架, 不初始化广告平台或远程分析服务.</summary>
    internal static class AdTrackerTest
    {
        /// <summary>分配不同业务标识和事件标识, 运行周期切换后仍保持唯一.</summary>
        internal static void UniqueIds()
        {
            // 两次初始化都从首个序号开始, 因此必须由运行标识隔离.
            var ids = new HashSet<string>();
            for (var run = 0; run < 2; run++)
            {
                var sink = new RecordingAdEventSink();
                var tracker = new AdTracker(sink);
                TestAssert.That(ids.Add(tracker.SessionId), "运行标识重复.");

                // 连续生成不同类型的 ID, 业务编号不能在事件序号中留下空洞.
                for (var index = 0; index < 100; index++)
                {
                    var data = new AdEventData
                    {
                        DecisionId = tracker.NewDecisionId(),
                        LoadId = tracker.NewLoadId(),
                        ShowId = tracker.NewShowId(),
                        RevenueId = tracker.NewRevenueId()
                    };
                    tracker.Track(AdEventType.RevenuePaid, AdFormat.REWARDED, data);

                    // 校验接收器实际拿到的 ID, 包括跨周期和跨类型的重复.
                    var current = sink.Events[index];
                    TestAssert.That(current.SessionId == tracker.SessionId && current.Sequence == index + 1, "事件运行标识或序号错误.");
                    TestAssert.That(ids.Add(current.EventId) && ids.Add(current.Data.DecisionId) && ids.Add(current.Data.LoadId)
                        && ids.Add(current.Data.ShowId) && ids.Add(current.Data.RevenueId), "事件或关联标识发生冲突.");
                }
            }
        }

        /// <summary>验证采集后复用业务数据不会改变先前的时间、档位关联和收益.</summary>
        internal static void Snapshot()
        {
            // 库存加载与展示分别属于两轮决策, 先提交展示再收到真实零收益.
            var sink = new RecordingAdEventSink();
            var tracker = new AdTracker(sink);
            var data = new AdEventData
            {
                LoadDecisionId = tracker.NewDecisionId(),
                DecisionId = tracker.NewDecisionId(),
                LoadId = tracker.NewLoadId(),
                ShowId = tracker.NewShowId(),
                Placement = "original"
            };
            var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            tracker.Track(AdEventType.ShowSubmitted, AdFormat.INTER, data);
            data.RevenueUsd = 0;
            tracker.Track(AdEventType.RevenuePaid, AdFormat.INTER, data);

            // 再修改调用方数据及取出的字段副本, 两个已投递事件仍应保留各自快照.
            data.Placement = "changed";
            var first = sink.Events[0];
            var paid = sink.Events[1];
            var copy = paid.Data;
            copy.RevenueUsd = 0.025;
            TestAssert.That(first.TimestampUtc >= start && paid.TimestampUtc <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                "事件时间没有使用 UTC 毫秒.");
            TestAssert.That(first.Format == AdFormat.INTER && first.EventType == AdEventType.ShowSubmitted && first.Data.Placement == "original",
                "原始事件被调用方的修改覆盖.");
            TestAssert.That(first.Data.ShowId == paid.Data.ShowId && paid.Data.LoadDecisionId == data.LoadDecisionId
                && paid.Data.DecisionId == data.DecisionId, "跨轮库存关联丢失.");
            TestAssert.That(first.Data.Ecpm == null && paid.Data.Ecpm == 0 && Math.Abs((copy.Ecpm ?? double.NaN) - 25) < 1e-9,
                "未知、零收益或非零收益折算错误.");

            // 新一轮采用后分别改动发送方和接收方的摘要, 已记录的决策仍应保留当时的国家和真实零值.
            var summary = new AdDecisionSummary { DecisionCountry = "JP", ProbeCount24H = 0 };
            tracker.Track(AdEventType.DecisionSelected, AdFormat.INTER, new AdEventData { DecisionSummary = summary });
            summary.DecisionCountry = "US";
            var received = sink.Events[2].Data.DecisionSummary;
            received.ProbeCount24H = 1;

            // 决策时未检查基准, 未知状态应保留为空.
            var recorded = sink.Events[2].Data.DecisionSummary;
            TestAssert.That(recorded.DecisionCountry == "JP" && recorded.ProbeCount24H == 0 && recorded.BaseReady == null,
                "决策摘要被其他调用方改写, 或未知就绪状态丢失.");
        }

        /// <summary>首个接收器重入并抛错时, 其他接收器仍按原顺序收到相同事件.</summary>
        internal static void ReentrantFailure()
        {
            // 第一个接收器处理请求时同步产生失败事件, 随后模拟写入失败.
            var first = new RecordingAdEventSink();
            var second = new RecordingAdEventSink();
            var tracker = new AdTracker(first, second);
            first.OnTrack = current =>
            {
                if (current.EventType != AdEventType.LoadRequested)
                    return;

                tracker.Track(AdEventType.LoadFailed, current.Format, current.Data);
                throw new InvalidOperationException("模拟接收器异常.");
            };

            // 继续投递另一个格式, 验证异常没有中断队列或禁用原接收器.
            tracker.Track(AdEventType.LoadRequested, AdFormat.INTER, new AdEventData { LoadId = tracker.NewLoadId() });
            tracker.Track(AdEventType.ShowRequested, AdFormat.REWARDED);
            var expected = new[] { AdEventType.LoadRequested, AdEventType.LoadFailed, AdEventType.ShowRequested };
            TestAssert.That(second.Events.Select(item => item.EventType).SequenceEqual(expected), "重入导致原事件被跳过或顺序颠倒.");
            TestAssert.That(first.Events.SequenceEqual(second.Events), "接收器未共享同一批事件实例.");
            TestAssert.That(second.Events[0].Data.LoadId == second.Events[1].Data.LoadId, "重入事件的加载标识丢失.");
        }

        /// <summary>多个调用方同时提交时, 验证各接收器收到连续一致的事件序列.</summary>
        internal static void ConcurrentOrder()
        {
            // 并行生成展示标识并提交事件, 不预设调用线程的调度顺序.
            var first = new RecordingAdEventSink();
            var second = new RecordingAdEventSink();
            var tracker = new AdTracker(first, second);
            const int count = 1000;
            Parallel.For(0, count, _ => tracker.Track(AdEventType.ShowRequested, AdFormat.REWARDED,
                new AdEventData { ShowId = tracker.NewShowId() }));

            // 所有提交者都返回后队列应已排空, 无丢失、重复或乱序.
            TestAssert.That(first.Events.Count == count && first.Events.SequenceEqual(second.Events), "并发分发丢失事件或顺序不一致.");
            TestAssert.That(first.Events.Select(item => item.Data.ShowId).Distinct().Count() == count, "并发展示标识发生冲突.");
            TestAssert.That(first.Events.Select((item, index) => item.Sequence == index + 1).All(valid => valid), "并发事件序号不连续.");
        }

        /// <summary>未配置接收器时跳过采集, 已配置时固定初始化顺序.</summary>
        internal static void SinkConfiguration()
        {
            // 空配置允许调用方直接跳过字段准备, 提交事件也应安全返回.
            var disabled = new AdTracker();
            TestAssert.That(!disabled.Enabled, "未注入接收器时仍启用了采集.");
            disabled.Track(AdEventType.ShowRequested, AdFormat.INTER);

            // 修改原数组不能替换已绑定的接收器.
            var sink = new RecordingAdEventSink();
            var sinks = new IAdEventSink[] { sink };
            var tracker = new AdTracker(sinks);
            sinks[0] = null;
            tracker.Track(AdEventType.ShowRequested, AdFormat.INTER);
            TestAssert.That(tracker.Enabled && sink.Events.Count == 1, "原数组变动影响了采集器配置.");
        }
    }
}
