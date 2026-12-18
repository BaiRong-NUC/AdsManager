using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tests.AI.Test.Decision;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Firebase;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>单格式可推进的真实备货流程. 所有平台请求和 Firebase 参数只保留在内存.</summary>
    internal sealed class ProbeScenario : IDisposable
    {
        private const long Start = 20000L * 86400000 - 1000; // 固定模拟日界, 跨日和到期均由调度器推进.
        internal AdFormat Format { get; } // 当前单独测试的格式.
        internal ManualScheduler Clock { get; } = new(); // 驱动过期和复核.
        internal AdStatisticsSink Stats { get; } // 同格式统计和额度.
        internal RecordingAdEventSink Events { get; } = new(); // 原始链条及双决策来源.
        internal RecordingAdLoader Loader { get; } = new(); // 仅记录平台发单.
        internal RecordingAdPresenter Presenter { get; } = new(); // 原始展示会话.
        internal AdProbeConfig Options { get; } = new() { Enabled = true, ConfirmAscendingFloors = _ => true }; // 独立开关.
        internal AdFlow Flow { get; } // 被测逻辑入口.
        internal string Country { get; set; } = "US"; // 下一轮唯一一次宿主输入.
        internal double Price { get; set; } = 6; // 与末次实收 5.6 和判定价 7 分开的常规预测价.
        internal int Predictions { get; private set; } // 验证正式选档、退档与跨轮回调的预测次数.
        internal Task<double?> PendingPrice { get; set; } // 按场景推迟预测完成, 检查异步换轮与过期.
        internal long Offset { get; set; } // 单独模拟设备时钟调整.
        internal Func<string, bool> Ready { get; set; } = _ => true; // 平台对已有库存的复核结果.
        internal List<(string Name, IReadOnlyDictionary<string, object> Data)> Rows { get; } = new(); // Firebase 本地参数.
        internal AdEvent Decision => Events.Events.Last(item => item.EventType == AdEventType.DecisionSelected); // 最新正式选档.
        internal int HighRequests => Loader.Requests.Count(pair => pair.AdUnitId == "high"); // 真实高档请求次数.

        /// <summary>以真实首轮正常选档和前两笔已确认的 8、6.5 价格初始化.</summary>
        /// <param name="format">需要验证的插屏或激励格式.</param>
        /// <param name="lower">常规梯度失败时是否启用退档.</param>
        internal ProbeScenario(AdFormat format, bool lower = true)
        {
            Format = format;
            Stats = new AdStatisticsSink(utcNow: UtcNow);
            var tracker = new AdTracker(UtcNow, Stats, Events, new FirebaseEventSink((name, row) => Rows.Add((name, row))));
            AdProbePolicyTest.Record(tracker, Format, 8, 6.5);

            // 两个格式都使用可识别的模拟单元名, 以 P10 为第一条分界.
            string[] ids = ["base", "low", "high"];
            var settings = Format == AdFormat.INTER
                ? new AdFlowConfig(interstitialIds: ids, interstitialBoundaries: [6.856], interstitialProbe: Options)
                : new AdFlowConfig(rewardedIds: ids, rewardedBoundaries: [6.856], rewardedProbe: Options);
            settings.Statistics = Stats;
            settings.LowerOnLoadFailure = lower;
            settings.ModelContext = () => new AdModelContext { Country = Country };
            Flow = new AdFlow(settings, Loader, Presenter, (_, id) => Ready(id), _ =>
            {
                Predictions++;
                return PendingPrice ?? Task.FromResult<double?>(Price);
            }, Clock, tracker);
            Flow.PreloadOnSdkReady();
        }

        /// <summary>为历史、事件和观察窗口返回同源的 UTC 毫秒.</summary>
        /// <returns>叠加了手动调度时间和设备调整的时间戳.</returns>
        private long UtcNow() => Start + (long)Clock.Elapsed.TotalMilliseconds + Offset;

        /// <summary>完成第三次普通展示, 只有正常关闭时才能开始下一轮.</summary>
        /// <param name="baseline">是否在第三次展示前就准备好基准.</param>
        /// <param name="settle">是否在关闭前交付第三笔收益.</param>
        /// <returns>第三次普通展示的会话, 可用于模拟迟到收益.</returns>
        internal AdShowSession CloseThird(bool baseline = true, bool settle = true)
        {
            if (baseline)
                Flow.OnAdLoaded(Format, "base");
            Flow.OnAdLoaded(Format, "low");
            TestAssert.That(Show(), "第三次普通展示发起失败.");
            var session = Presenter.Requests.Single();
            session.OnDisplayed();
            if (settle)
                session.OnRevenuePaid(0.0056, "network", "exact");
            session.OnAdClosed();
            return session;
        }

        /// <summary>通过对应格式的业务入口申请下一次展示.</summary>
        /// <param name="close">需要核实交付次数的关闭操作.</param>
        /// <param name="reward">激励奖励操作.</param>
        /// <returns>是否正常提交给模拟展示器.</returns>
        internal bool Show(Action close = null, Action reward = null) => Format == AdFormat.INTER
            ? Flow.TryShowInterstitial("GameWin", close)
            : Flow.TryShowRewarded("Booster", reward, close);

        /// <summary>停止在途决策和调度, 随后释放本地统计.</summary>
        public void Dispose()
        {
            Flow.Dispose();
            Clock.Dispose();
            Stats.Dispose();
        }
    }
}
