using System;
using System.Collections.Generic;
using LSFramework.Ads.Decision.Features.Persistence;
using LSFramework.Ads.Decision.Probing;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Tracking;

namespace LSFramework.Ads.Decision.Features
{
    /// <summary>与 JSONL 和远程接收器并列的本地增量统计入口.</summary>
    public sealed class AdStatisticsSink : IAdEventSink, IAdStatisticsReader, IAdProbeLedger, IDisposable
    {
        private readonly Dictionary<AdFormat, AdStatistics> _formats = new Dictionary<AdFormat, AdStatistics>(); // 分格式统计与快照锁.
        private readonly AdStatisticsPersistence _persistence; // 不传存储时只维护内存.
        private readonly Func<long> _utcNow; // 读取今日统计的 UTC 时钟.
        private bool _disposed; // 退出后拒收事件.

        /// <summary>在广告流程启动前恢复插屏和激励的历史摘要.</summary>
        /// <param name="store">可选存储, 由宿主提供.</param>
        /// <param name="utcNow">可选 UTC 毫秒时钟, 便于验证跨日读取.</param>
        public AdStatisticsSink(IAdStatisticsStore store = null, Func<long> utcNow = null)
        {
            this._utcNow = utcNow ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (store != null)
                this._persistence = new AdStatisticsPersistence(store, Capture);

            // 插屏与激励分别恢复自己的价格历史和上探额度.
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                var stored = this._persistence?.Restore(format) ?? new AdStatisticsSnapshot { Format = format };
                var state = stored.Copy(0, true);
                var repaired = RestoreProbe(state);
                this._formats.Add(format, new AdStatistics(state));
                if (repaired)
                    this._persistence?.Schedule(format);
            }
        }

        /// <summary>处理异常退出或损坏的频次信息, 正常安装无需额外写盘.</summary>
        /// <param name="state">当前格式已恢复的统计.</param>
        /// <returns>恢复过程改变了存档内容时为真.</returns>
        private bool RestoreProbe(AdStatisticsSnapshot state)
        {
            // 频次未知时, 等待完整的 24 小时滚动窗口, 避免通过损坏记录重置当日额度.
            var history = state.Probe;
            if (history == null || !history.Valid(state.Displayed))
            {
                state.Probe = new AdProbeHistory { InvalidUntilUtcMs = this._utcNow() + AdProbeHistory.DayMs };
                AdsLog.Warn($"上探频次记录无效, format={state.Format}, 本次滚动窗口只走常规选档.");
                return true;
            }

            // 上次运行的库存已丢失. 真实发单仍计入额度, 从恢复时的展示序号重新积累.
            return history.Pending && history.Finish(history.DecisionId, "Interrupted", state.Displayed, this._utcNow());
        }

        /// <inheritdoc/>
        bool IAdProbeLedger.TryStart(AdFormat format, string decisionId, string showId, long startedUtcMs)
        {
            // 以取得加载权后的时间和最新展示再次核对, 防止选档与发单之间发生重入或超时.
            AdProbeHistory previous;
            AdStatisticsSnapshot state;
            lock (this._formats)
            {
                if (this._disposed || !this._formats.TryGetValue(format, out var statistics))
                    return false;
                state = statistics.State;
                if (state.Confirmed.Count != AdStatisticsSnapshot.ShowWindow || state.Confirmed[0].ShowId != showId ||
                    startedUtcMs < state.Confirmed[0].DisplayedUtcMs ||
                    startedUtcMs - state.Confirmed[2].DisplayedUtcMs > AdProbeHistory.WindowMs)
                    return false;
                previous = state.Probe.Copy();
                if (!state.Probe.TryStart(decisionId, startedUtcMs))
                    return false;
                this._persistence?.Schedule(format);
            }

            // 常规统计继续合并写盘. 仅真实上探需要在调用平台前确保持久化, 写盘期间释放统计锁.
            if (this._persistence?.Flush(format) != false)
                return true;

            // 没有发给平台的请求不占次数. 回滚仍属于此次尝试的状态, 后续刷新可重试写盘.
            lock (this._formats)
            {
                if (state.Probe.DecisionId == decisionId)
                    state.Probe = previous;
            }
            return false;
        }

        /// <inheritdoc/>
        void IAdProbeLedger.Finish(AdFormat format, string decisionId, string result)
        {
            lock (this._formats)
            {
                if (this._disposed || !this._formats.TryGetValue(format, out var statistics))
                    return;
                var state = statistics.State;
                if (state.Probe.Finish(decisionId, result, state.Displayed, this._utcNow()))
                    this._persistence?.Schedule(format);
            }
        }

        /// <summary>同步更新统计, 仅在数据变化后安排后台保存.</summary>
        /// <param name="adEvent">当前运行共享采集器分发的事件.</param>
        public void Track(AdEvent adEvent)
        {
            if (adEvent == null)
            {
                AdsLog.Warn("收到空统计事件, 已忽略.");
                return;
            }

            // 只为展示关联和价格结算进入统计锁, 其他事件仍由采集器正常分发.
            var type = adEvent.EventType;
            if (type != AdEventType.ShowSubmitted && type != AdEventType.ShowSucceeded &&
                type != AdEventType.ShowFailed && type != AdEventType.ShowClosed && type != AdEventType.RevenuePaid)
                return;

            // 在同一把锁内更新展示关联并登记持久化需求.
            lock (this._formats)
            {
                if (this._disposed || !this._formats.TryGetValue(adEvent.Format, out var statistics))
                    return;
                if (statistics.Apply(adEvent))
                    this._persistence?.Schedule(adEvent.Format);
            }
        }

        /// <summary>按格式读取当前独立统计.</summary>
        /// <param name="format">查询格式.</param>
        /// <returns>无支持格式时返回空摘要.</returns>
        public AdStatisticsSnapshot Read(AdFormat format)
        {
            lock (this._formats)
            {
                return this._formats.TryGetValue(format, out var statistics)
                    ? statistics.Snapshot(this._utcNow(), false)
                    : new AdStatisticsSnapshot { Format = format };
            }
        }

        /// <summary>在短锁内复制供后台写入的完整摘要.</summary>
        /// <param name="format">已变更格式.</param>
        /// <returns>包含去重关联的独立副本.</returns>
        private AdStatisticsSnapshot Capture(AdFormat format)
        {
            lock (this._formats)
                return this._formats[format].Snapshot(this._utcNow(), true);
        }

        /// <summary>在失焦或主动请求时提交当前变更.</summary>
        public void Flush() => this._persistence?.Flush();

        /// <summary>先停止接收事件, 再在统计锁外等待保存结束.</summary>
        public void Dispose()
        {
            lock (this._formats)
            {
                if (this._disposed)
                    return;
                this._disposed = true;
            }
            this._persistence?.Dispose();
        }
    }
}
