using System;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Decision.Probing
{
    /// <summary>只根据本轮可见的同格式历史计算上探候选, 实际库存由 Flow 复核.</summary>
    internal static class AdProbePolicy
    {
        private const double RetainedPrice = 0.8; // 美国插屏历史回放采用至少 20% 跌幅.
        private const double Multiplier = 1 / RetainedPrice; // 恰好补回 20% 下跌对应的查档倍率 1.25.

        /// <summary>按真实发单时间确定首次选库存机会是否仍在有效期内.</summary>
        /// <param name="start">本轮发单的 UTC 毫秒.</param>
        /// <param name="now">进入选库存前的 UTC 毫秒.</param>
        /// <returns>从发单时刻起至满 30 分钟前为真, 时钟倒退时为假.</returns>
        internal static bool InWindow(long start, long now) => now >= start && now - start < AdProbeHistory.WindowMs;

        /// <summary>按确认展示顺序核对最近三笔, 不跳过待结算记录寻找更早的价格.</summary>
        /// <param name="config">已确认允许上探的单元表.</param>
        /// <param name="history">预测前读取的同格式历史.</param>
        /// <param name="closedShowId">刚正常关闭的展示键, 首次启动或展示未确认时为空.</param>
        /// <param name="summary">常规参考价和档位已经固定, 此处仅补充实收历史、提档计算和频次.</param>
        /// <param name="now">模型返回后的 UTC 毫秒, 用于复核历史是否仍在窗口内.</param>
        /// <returns>不符合条件时的原因, 需要进一步检查库存时为空.</returns>
        internal static string Evaluate(AdUnitConfig config, AdStatisticsSnapshot history,
            string closedShowId, AdDecisionSummary summary, long now)
        {
            if (history == null || history.Format != config.Format)
                return "NoHistory";
            var captured = history.CapturedUtcMs;
            history.Probe.Describe(captured, summary);
            if (string.IsNullOrEmpty(closedShowId) || history.Confirmed.Count != 3)
                return "NoHistory";

            // 时间和序号都必须连续有效, 同一毫秒的展示以确认序号区分.
            var current = history.Confirmed[0];
            var middle = history.Confirmed[1];
            var first = history.Confirmed[2];
            if (current.ShowId != closedShowId || current.Order != history.Displayed ||
                current.Order != middle.Order + 1 || middle.Order != first.Order + 1 ||
                first.DisplayedUtcMs <= 0 || first.DisplayedUtcMs > middle.DisplayedUtcMs ||
                middle.DisplayedUtcMs > current.DisplayedUtcMs || current.DisplayedUtcMs > captured || now < captured)
                return "InvalidHistory";
            summary.WindowMs = current.DisplayedUtcMs - first.DisplayedUtcMs;
            if (now - first.DisplayedUtcMs > AdProbeHistory.WindowMs)
                return "OutsideWindow";
            if (!IsOrdinary(first) || !IsOrdinary(middle) || !IsOrdinary(current) || first.Order <= history.Probe.EndOrder)
                return "NeedNormalShows";
            if (!(first.Ecpm is { } a) || !(middle.Ecpm is { } b) || !(current.Ecpm is { } c))
                return "PendingRevenue";
            if (first.RevenueUtcMs > captured || middle.RevenueUtcMs > captured || current.RevenueUtcMs > captured)
                return "InvalidHistory";

            // 比较保留比例而非用浮点减法比较 0.2, 使 10 到 8 恰好命中门槛.
            summary.SecondEcpm = b;
            summary.ThirdEcpm = a;
            if (!(a > 0 && a <= double.MaxValue && b > 0 && b <= double.MaxValue && c > 0 && c <= double.MaxValue))
                return "InvalidPrice";
            summary.DecayRate = 1 - c / a;
            summary.DeclineCount = b > c ? 1 : 0;
            if (b > c && a > b)
                summary.DeclineCount = 2;
            if (summary.DeclineCount != 2 || c > a * RetainedPrice)
                return "NoDecay";

            // N 已由模型预测价 P 冻结. 只使用最新确认展示实收 C 计算 S, 不允许用 C 重选 N.
            if (!(summary.NormalTier is { } normal) || normal <= AdTier.Base || c > double.MaxValue / Multiplier)
                return "InvalidPrice";
            summary.ProbeMultiplier = Multiplier;
            summary.ProbeEcpm = c * Multiplier;
            summary.ProbeTier = (AdTier)Math.Min((int)config.TierFor(summary.ProbeEcpm.Value), (int)normal + 1);
            if ((int)normal == config.AdUnitIds.Count)
                return "TopTier";
            if (summary.ProbeTier < normal)
                return "BelowNormal";
            if (summary.ProbeTier == normal)
                return "SameTier";
            return history.Probe.Restriction(now);
        }

        /// <summary>上探、上探兜底及其跨轮复用的结果都不能作为普通价格样本.</summary>
        /// <param name="record">确认展示时固定的记录.</param>
        /// <returns>普通基准或常规梯度展示为真.</returns>
        private static bool IsOrdinary(AdShowRecord record) =>
            record.Source == AdShowSource.Base || record.Source == AdShowSource.Normal;
    }
}
