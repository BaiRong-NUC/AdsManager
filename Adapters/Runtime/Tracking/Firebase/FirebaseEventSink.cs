using System;
using System.Collections.Generic;
using System.Globalization;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Adapters.Runtime.Tracking.Firebase
{
    /// <summary>把完整样本拆成 Firebase 可接收的标量参数, SDK 初始化、同意状态和投递由宿主控制.</summary>
    public sealed class FirebaseEventSink : IAdEventSink
    {
        private readonly Action<string, IReadOnlyDictionary<string, object>> _log; // 游戏现有 Analytics 事件入口.

        /// <summary>绑定只接收字符串、长整数和双精度数的事件出口.</summary>
        /// <param name="log">在允许采集时调用 Firebase Analytics 的宿主方法.</param>
        public FirebaseEventSink(Action<string, IReadOnlyDictionary<string, object>> log)
        {
            this._log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <inheritdoc/>
        public void Track(AdEvent adEvent)
        {
            // 主事件保留生命周期和关联键, 未提供的数值不写零.
            var data = adEvent.Data;
            var row = Header(adEvent);
            row["event_type"] = adEvent.EventType.ToString();
            row["occurred_at_ms"] = adEvent.TimestampUtc;
            Add(row, "decision_id", data.DecisionId);
            Add(row, "load_decision_id", data.LoadDecisionId);
            Add(row, "load_id", data.LoadId);
            Add(row, "parent_load_id", data.ParentLoadId);
            Add(row, "show_id", data.ShowId);
            Add(row, "revenue_id", data.RevenueId);
            Add(row, "ad_unit_id", data.AdUnitId);
            Add(row, "placement", data.Placement);
            Add(row, "target_tier", (long?)data.TargetTier);
            Add(row, "actual_tier", (long?)data.ActualTier);
            Add(row, "target_available", data.TargetAvailable);
            Add(row, "is_fallback", data.IsFallback);
            Add(row, "load_reason", data.LoadReason?.ToString());
            Add(row, "retry_count", data.RetryCount);
            Add(row, "retry_delay_ms", data.RetryDelayMs);
            Add(row, "load_duration_ms", data.LoadDurationMs);
            Add(row, "cache_duration_ms", data.CacheDurationMs);
            Add(row, "show_duration_ms", data.ShowDurationMs);
            Add(row, "show_wait_ms", data.ShowWaitMs);
            Add(row, "reject_reason", data.RejectReason?.ToString());
            Add(row, "error_code", data.ErrorCode);
            Add(row, "error_class", data.ErrorMessage);
            Add(row, "revenue_usd", data.RevenueUsd);
            Add(row, "ad_network", data.Network);
            Add(row, "precision", data.Precision);
            Send("ls_ad_event", row);

            // 同一决策分开保存预推与采用时刻, 避免用采用后的库存训练预推模型.
            if (data.PredictionInput.HasValue)
                Sample(adEvent, "prediction", data.PredictionInput.Value);
            if (data.Sample.HasValue)
                Sample(adEvent, "current", data.Sample.Value);
        }

        /// <summary>拆分训练输入、环境和每档候选, 子事件保留来源键和独立去重键.</summary>
        /// <param name="item">原始生命周期事件.</param>
        /// <param name="kind">预推或当前快照.</param>
        /// <param name="sample">已冻结的数据.</param>
        private void Sample(AdEvent item, string kind, AdTrainingSample sample)
        {
            var candidates = sample.Candidates ?? Array.Empty<AdCandidate>();
            var row = Header(item, kind, "sample");
            row["captured_at_ms"] = sample.CapturedUtcMs;
            row["through_seq"] = sample.ThroughSequence;
            row["tier_count"] = (long)candidates.Length;
            row["local_hour"] = (long)sample.LocalHour;
            row["day_of_week"] = (long)sample.DayOfWeek;
            row["offset_minutes"] = (long)sample.OffsetMinutes;
            row["session_duration_ms"] = sample.SessionDurationMs;
            Add(row, "previous_tier", sample.PreviousTier);
            Add(row, "previous_actual_tier", sample.PreviousActualTier);
            Add(row, "previous_available", sample.PreviousAvailable);
            Add(row, "assumed_available", sample.AssumedAvailable);
            Add(row, "last_ecpm", sample.LastEcpm);
            Add(row, "selection_reason", sample.SelectionReason);
            Send("ls_ad_sample", row);

            // 环境使用独立事件, 避免重复附加到每个候选.
            var environment = sample.Environment;
            row = Header(item, kind, "environment");
            Add(row, "app_version", environment.AppVersion);
            Add(row, "app_platform", environment.Platform);
            Add(row, "country", environment.Country);
            Add(row, "device_brand", environment.DeviceBrand);
            Add(row, "device_model", environment.DeviceModel);
            Add(row, "os_version", environment.OsVersion);
            Add(row, "device_performance", environment.DevicePerformance);
            Add(row, "network_type", environment.NetworkType);
            Add(row, "install_days", environment.InstallDays);
            Add(row, "player_segment", environment.PlayerSegment);
            Add(row, "strategy_version", environment.StrategyVersion);
            Add(row, "model_version", environment.ModelVersion);
            Add(row, "config_version", environment.ConfigVersion);
            Add(row, "experiment_group", environment.ExperimentGroup);
            Add(row, "is_test", environment.IsTest);
            Send("ls_ad_environment", row);

            // 独立拆分游戏统计, 未授权时不生成玩家事件.
            if (sample.Player.HasValue)
            {
                var player = sample.Player.Value;
                row = Header(item, kind, "player");
                Add(row, "current_level", player.CurrentLevel);
                Add(row, "total_play_time_sec", player.TotalPlayTime);
                Add(row, "today_play_time_sec", player.TodayPlayTime);
                Add(row, "active_days", player.ActiveDays);
                Add(row, "is_payer", player.IsPayer);
                Add(row, "total_purchase_usd", player.TotalPurchaseUsd);
                Add(row, "purchase_count", player.PurchaseCount);
                Add(row, "days_since_last_purchase", player.DaysSinceLastPurchase);
                Add(row, "session_count", player.SessionCount);
                Add(row, "acquisition_channel", player.AcquisitionChannel);
                Send("ls_ad_player", row);
            }

            // 每个候选独立成行, 不把未发单的档位记为加载失败.
            foreach (var candidate in candidates)
            {
                row = Header(item, kind, "tier" + candidate.Tier.ToString(CultureInfo.InvariantCulture));
                row["candidate_tier"] = (long)candidate.Tier;
                Add(row, "ad_unit_id", candidate.AdUnitId);
                Add(row, "floor_usd", candidate.FloorUsd);
                Add(row, "inventory_state", candidate.State);
                Add(row, "is_retrying", candidate.IsRetrying);
                Add(row, "cache_age_ms", candidate.CacheAgeMs);
                Add(row, "load_id", candidate.LoadId);
                Send("ls_ad_candidate", row);
            }
        }

        /// <summary>主事件沿用本地标识, 子事件使用可重复生成的后缀.</summary>
        /// <param name="item">原事件.</param>
        /// <param name="kind">快照类型.</param>
        /// <param name="part">分片标识.</param>
        /// <returns>每次独立创建的参数字典.</returns>
        private static Dictionary<string, object> Header(AdEvent item, string kind = null, string part = null)
        {
            var row = new Dictionary<string, object>
            {
                ["schema_version"] = 1L, ["tracking_session_id"] = item.SessionId,
                ["event_id"] = item.EventId, ["event_seq"] = item.Sequence, ["ad_format"] = item.Format.ToString()
            };
            if (kind != null)
            {
                row["event_id"] = item.EventId + "-" + kind + "-" + part;
                row["source_event_id"] = item.EventId;
                row["sample_kind"] = kind;
            }
            return row;
        }

        /// <summary>转换 Analytics 支持的类型, 不截断长字符串以免合并不同单元.</summary>
        /// <param name="row">目标事件.</param>
        /// <param name="key">固定参数名.</param>
        /// <param name="value">可空业务值.</param>
        private static void Add(Dictionary<string, object> row, string key, object value)
        {
            if (value == null)
                return;
            if (value is string text && text.Length > 100)
            {
                AdsLog.Warn($"分析参数过长, key={key}, 省略该字段.");
                return;
            }
            row[key] = value is bool || value is int ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : value;
        }

        /// <summary>投递前检查参数数量, 避免静默丢失尾部参数.</summary>
        /// <param name="name">事件名.</param>
        /// <param name="row">已过滤的事件参数.</param>
        private void Send(string name, Dictionary<string, object> row)
        {
            if (row.Count > 25)
                throw new InvalidOperationException($"分析事件参数超限, name={name}, count={row.Count}.");
            this._log(name, row);
        }
    }
}
