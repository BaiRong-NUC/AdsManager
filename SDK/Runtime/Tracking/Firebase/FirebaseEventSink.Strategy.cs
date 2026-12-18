using System.Collections.Generic;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Firebase
{
    public sealed partial class FirebaseEventSink
    {
        /// <summary>把采用时的目标和选档前已知的标量映射到同一条决策记录.</summary>
        /// <param name="item">正式采用原始目标的事件.</param>
        private void TrackDecision(AdEvent item)
        {
            var data = item.Data;
            if (string.IsNullOrWhiteSpace(data.DecisionId))
            {
                AdsLog.Warn($"决策缺少标识, eventId={item.EventId}, 跳过决策上报.");
                return;
            }

            // 决策开始时间与异步完成时间可以不同. 只读取本轮摘要, 不重新读取宿主或库存.
            var summary = data.DecisionSummary;
            var country = summary?.DecisionCountry;
            var row = new Dictionary<string, object>(25);
            Add(row, "decision_id", data.DecisionId);
            Add(row, "decision_time_ms", summary?.DecisionTimeMs);
            Add(row, "decision_country", string.IsNullOrWhiteSpace(country) ? "UNKNOWN" : country);
            Add(row, "ad_format", item.Format.ToString());
            Add(row, "policy_version", summary?.PolicyVersion ?? "UNKNOWN");
            Add(row, "config_version", summary?.ConfigVersion ?? "UNKNOWN");
            Add(row, "target_tier", (int?)data.TargetTier);
            Add(row, "is_probe", summary?.IsProbe);
            Add(row, "selection_reason", data.SelectionReason);

            // 决策保留 P 对应的参考价、最新确认展示的 C 及由 C 计算的 S. 未结算价格留空.
            Add(row, "reference_ecpm", summary?.ReferenceEcpm);
            Add(row, "normal_tier", (int?)summary?.NormalTier);
            Add(row, "probe_multiplier", summary?.ProbeMultiplier);
            Add(row, "probe_ecpm", summary?.ProbeEcpm);
            Add(row, "probe_tier", (int?)summary?.ProbeTier);
            Add(row, "ecpm_lag_1", summary?.LatestEcpm);
            Add(row, "ecpm_lag_2", summary?.SecondEcpm);
            Add(row, "ecpm_lag_3", summary?.ThirdEcpm);
            Add(row, "window_ms", summary?.WindowMs);
            Add(row, "decay_rate", summary?.DecayRate);
            Add(row, "decline_count", summary?.DeclineCount);
            Add(row, "base_ready", summary?.BaseReady);

            // 频次只描述此次决策之前的发单, 不将本轮预期请求提前计入.
            Add(row, "probe_count_24h", summary?.ProbeCount24H);
            Add(row, "seconds_since_probe", summary?.SecondsSinceProbe);
            Add(row, "normal_shows_since_probe", summary?.NormalShowsSinceProbe);
            Add(row, "last_probe_result", summary?.LastProbeResult);
            Send("ls_ad_decision", row);

            // 两个点位沿用同一个完整决策标识. 后续库存反馈、退档和重试不会再次发送.
            Send("ls_ad_snapshot", FirebaseSnapshotEncoder.Encode(data));
        }

        /// <summary>按业务机会的当前状态附加已知字段, 保留原决策和实际库存两条来源.</summary>
        /// <param name="item">请求、拒绝、提交、展示确认、失败或关闭事件.</param>
        private void TrackOpportunity(AdEvent item)
        {
            // 同一机会在各阶段共享 ShowId, 仅实际发生的状态变化才上报.
            var status = item.EventType switch
            {
                AdEventType.ShowRequested => "requested",
                AdEventType.ShowRejected => "rejected",
                AdEventType.ShowSubmitted => "submitted",
                AdEventType.ShowSucceeded => "displayed",
                AdEventType.ShowFailed => "failed",
                AdEventType.ShowClosed => "closed",
                _ => null
            };
            if (status == null)
                return;

            var data = item.Data;
            if (string.IsNullOrWhiteSpace(data.ShowId))
            {
                AdsLog.Warn($"展示机会缺少标识, eventId={item.EventId}, 跳过展示机会上报.");
                return;
            }

            // 无库存与提交后失败各自先报失败详情, 再以相同机会键记录状态.
            var noInventory = item.EventType == AdEventType.ShowRejected && data.RejectReason == AdRejectReason.NoInventory;
            if (noInventory || item.EventType == AdEventType.ShowFailed)
                TrackFailure(item);

            // 尚无决策的机会也记录. 业务版位和对局信息始终取请求时的副本.
            var row = new Dictionary<string, object>(21);
            Add(row, "show_id", data.ShowId);
            Add(row, "event_id", item.EventId);
            Add(row, "status_time_ms", item.TimestampUtc);
            Add(row, "ad_format", item.Format.ToString());
            Add(row, "placement", data.Placement);
            Add(row, "show_status", status);
            Add(row, "decision_id", data.DecisionId);
            Add(row, "target_tier", (int?)data.TargetTier);
            Add(row, "level_id", data.ShowContext?.LevelId);
            Add(row, "unit_id", data.ShowContext?.UnitId);
            Add(row, "flag", data.ShowContext?.Flag);

            // 全屏忙和格式停用在选库存之前结束, 无库存则已经检查过可用性.
            var rejected = item.EventType == AdEventType.ShowRejected;
            var submitted = !rejected && item.EventType != AdEventType.ShowRequested;
            if (submitted || noInventory)
            {
                if (data.DecisionId != null)
                    Add(row, "is_first_opportunity", data.IsFirstOpportunity);
                Add(row, "target_ready", data.TargetReady);
                Add(row, "base_ready", data.BaseReady);
            }

            // 只有提交之后才能绑定库存. 兜底时仍保留当前决策和之前发单的加载 ID.
            if (submitted)
            {
                Add(row, "ad_unique_id", data.LoadId);
                Add(row, "load_decision_id", data.LoadDecisionId);
                Add(row, "actual_tier", (int?)data.ActualTier);
                Add(row, "is_fallback", data.IsFallback);
                if (data.IsFallback == true)
                    Add(row, "fallback_reason", data.FallbackReason);
            }

            // 只在首次可确定等待耗时的阶段发送, 正常关闭或已展示后失败不重复统计.
            if (rejected)
                Add(row, "reject_reason", data.RejectReason?.ToString());
            if (rejected || item.EventType == AdEventType.ShowSucceeded ||
                (item.EventType == AdEventType.ShowFailed && !data.ShowDurationMs.HasValue))
                Add(row, "show_wait_ms", data.ShowWaitMs);
            Send("ls_ad_opportunity", row);
        }
    }
}
