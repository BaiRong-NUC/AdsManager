using System;
using System.Collections.Generic;
using System.Globalization;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Firebase
{
    /// <summary>默认自动转发决策、加载、展示机会、展示请求、失败和收益事件.</summary>
    public sealed class FirebaseEventSink : IAdEventSink
    {
        private readonly Action<string, IReadOnlyDictionary<string, object>> _log; // 统一事件输出.
        private readonly Action<AdEvent, IReadOnlyDictionary<string, object>> _impression; // 唯一的收益处理入口.
        private readonly FirebaseStrategyEventSink _strategy; // 随广告出口自动绑定的决策与展示机会映射.

        /// <summary>由 SDK 统一发送 MAX 广告事件, 同一笔收益不再由游戏重复发送.</summary>
        /// <param name="log">已检查授权的事件出口, 可绑定 Unity Firebase 或游戏已有方法.</param>
        /// <returns>同时负责新增事件和 MAX 展示收益的接收器.</returns>
        public static FirebaseEventSink CreateMax(Action<string, IReadOnlyDictionary<string, object>> log)
        {
            return CreateMax(log, true);
        }

        /// <summary>按宿主的兼容设置创建 MAX 自动上报出口.</summary>
        /// <param name="log">统一授权后的事件发送方法.</param>
        /// <param name="enableStrategyEvents">是否附加决策与展示机会的标量上报.</param>
        /// <returns>负责广告事件和已归属收益的接收器.</returns>
        public static FirebaseEventSink CreateMax(
            Action<string, IReadOnlyDictionary<string, object>> log,
            bool enableStrategyEvents)
        {
            return new FirebaseEventSink(log, (item, extra) =>
            {
                // 未匹配的通知可能是重复回调, 保留内部记录, 不自动计入收入.
                var data = item.Data;
                if (item.EventType != AdEventType.RevenuePaid || !(data.RevenueUsd >= 0 && data.RevenueUsd <= double.MaxValue))
                    return;

                // Firebase 标准金额为单次美元收益, 与加载估值和预测 eCPM 分离.
                var row = new Dictionary<string, object>
                {
                    ["ad_platform"] = "AppLovin",
                    ["ad_format"] = item.Format.ToString(),
                    ["currency"] = "USD",
                    ["value"] = data.RevenueUsd.Value
                };
                Add(row, "ad_unit_name", data.AdUnitId);
                Add(row, "ad_source", data.Network);
                Add(row, "placement", data.Placement);
                Add(row, "level_id", data.ShowContext?.LevelId);
                Add(row, "unit_id", data.ShowContext?.UnitId);
                foreach (var pair in extra)
                    row.Add(pair.Key, pair.Value);
                log("ad_impression", row);
            }, enableStrategyEvents);
        }

        /// <summary>启用数据组协议, 游戏只在原收益入口合并新增字段.</summary>
        /// <param name="log">加载、展示请求和失败事件的授权转发入口.</param>
        /// <param name="impression">接收收益事实和待合并字段, 包括无法归属的收益.</param>
        public FirebaseEventSink(Action<string, IReadOnlyDictionary<string, object>> log,
            Action<AdEvent, IReadOnlyDictionary<string, object>> impression)
            : this(log, impression, true)
        {
        }

        /// <summary>为 SDK 直报和游戏自有计收入口绑定同一套广告点位.</summary>
        /// <param name="log">每次调用都会检查授权的事件出口.</param>
        /// <param name="impression">唯一的展示收益接收方法.</param>
        /// <param name="enableStrategyEvents">已有单独策略出口的宿主可关闭内置映射, 避免重复发送.</param>
        public FirebaseEventSink(
            Action<string, IReadOnlyDictionary<string, object>> log,
            Action<AdEvent, IReadOnlyDictionary<string, object>> impression,
            bool enableStrategyEvents)
        {
            this._log = log ?? throw new ArgumentNullException(nameof(log));
            this._impression = impression ?? throw new ArgumentNullException(nameof(impression));

            // 复用同一个安全发送方法, 单个点位发送异常不会中断其他点位和广告流程.
            if (enableStrategyEvents)
                this._strategy = new FirebaseStrategyEventSink(Send);
        }

        /// <summary>根据生命周期自动上报广告点位, 同一展示阶段可同时触发旧版请求和机会状态.</summary>
        /// <param name="item">已绑定实际库存及展示上下文的事件.</param>
        public void Track(AdEvent item)
        {
            var data = item.Data;
            switch (item.EventType)
            {
                case AdEventType.LoadRequested:
                case AdEventType.LoadSucceeded:
                case AdEventType.LoadFailed:
                    TrackLoad(item);
                    break;
                case AdEventType.ShowSubmitted:
                    TrackShow(item, true);
                    break;
                case AdEventType.ShowRejected when data.RejectReason == AdRejectReason.NoInventory:
                    // 旧版激励在未就绪时也记录点击, 插屏仅记录实际提交.
                    if (item.Format == AdFormat.REWARDED)
                        TrackShow(item, false);
                    TrackFailure(item);
                    break;
                case AdEventType.ShowFailed:
                    TrackFailure(item);
                    break;
                case AdEventType.RevenuePaid:
                case AdEventType.RevenueUnmatched:
                    // 不在此调用 LogEvent, 无法归属时也保留原收益事实.
                    var extra = new Dictionary<string, object>();
                    if (item.EventType == AdEventType.RevenuePaid)
                    {
                        // 迟到收益沿用原展示的决策和实际库存, 自定义出口与 MAX 直报共用这组字段.
                        Add(extra, "decision_id", data.DecisionId);
                        Add(extra, "show_id", data.ShowId);
                        Add(extra, "revenue_id", data.RevenueId);
                        Add(extra, "ad_unique_id", data.LoadId);
                        Add(extra, "flag", data.ShowContext?.Flag);

                        // 同一版位可对应多种奖励, 迟到收益只能使用原展示快照.
                        var rewardType = data.ShowContext?.RewardType;
                        if (item.Format == AdFormat.REWARDED && !string.IsNullOrWhiteSpace(rewardType))
                            Add(extra, "reward_type", rewardType);
                    }
                    this._impression(item, extra);
                    break;
            }

            // 旧版展示和失败事件先按原时机发送, 再记录同一机会的状态变化.
            this._strategy?.Track(item);
        }

        /// <summary>沿用旧版展示请求的三个参数, 不把提交当作实际曝光.</summary>
        /// <param name="item">已提交或未取得库存的展示机会.</param>
        /// <param name="ready">本次请求是否取得可展示库存.</param>
        private void TrackShow(AdEvent item, bool ready)
        {
            var row = new Dictionary<string, object> { ["ad_format"] = item.Format.ToString() };
            Add(row, "placement", item.Data.Placement);
            Add(row, "is_ready", ready);
            Send("ls_ad_show", row);
        }

        /// <summary>每次实际发单和对应的首次终态各发送一条, 共享完整加载标识.</summary>
        /// <param name="item">加载请求或加载结果.</param>
        private void TrackLoad(AdEvent item)
        {
            var data = item.Data;
            var row = new Dictionary<string, object> { ["ad_format"] = item.Format.ToString() };
            Add(row, "ad_unit_name", data.AdUnitId);
            Add(row, "ad_unique_id", data.LoadId);
            if (item.EventType == AdEventType.LoadRequested)
            {
                // 使用发单时的 UTC 时间和实际档位. 同轮退档沿用原预测价, 仅同档重试有父请求.
                Add(row, "decision_id", data.LoadDecisionId ?? data.DecisionId);
                Add(row, "request_time_ms", item.TimestampUtc);
                Add(row, "load_reason", data.LoadReason?.ToString());
                Add(row, "actual_tier", (int?)data.ActualTier);
                if (data.LoadReason == AdLoadReason.Retry)
                    Add(row, "parent_load_id", data.ParentLoadId);
                Add(row, "predicted_value", data.PredictedEcpm);
                Send("ls_ad_request", row);
                return;
            }

            // 整次耗时在渠道分片前写入, 为响应编码器保留正确的参数预算.
            var success = item.EventType == AdEventType.LoadSucceeded;
            Add(row, "success", success);
            Add(row, "load_duration_ms", data.LoadDurationMs);

            // 成功只记录平台估值, 失败独立记录同一单元的连续失败次数.
            if (success)
                AddValue(row, data);
            else
            {
                Add(row, "retry_times", data.ConsecutiveFailures);
                Add(row, "code", data.ErrorCode);
                Add(row, "message", data.ErrorMessage);
            }
            NetworkResponseEncoder.Append(row, data.Responses);
            Send("ls_ad_load", row);
        }

        /// <summary>未取得库存与提交后失败分开记录, 不从下一轮库存反查.</summary>
        /// <param name="item">本次机会的拒绝或失败事件.</param>
        private void TrackFailure(AdEvent item)
        {
            var data = item.Data;
            var ready = item.EventType == AdEventType.ShowFailed;
            var row = new Dictionary<string, object> { ["ad_format"] = item.Format.ToString() };
            // 无库存也有业务机会, 只在实际提交过展示时关联具体的加载 ID.
            Add(row, "decision_id", data.DecisionId);
            Add(row, "show_id", data.ShowId);
            Add(row, "level_id", data.ShowContext?.LevelId);
            Add(row, "unit_id", data.ShowContext?.UnitId);
            Add(row, "flag", data.ShowContext?.Flag);
            Add(row, "placement", data.Placement);
            Add(row, "is_ready", ready);

            // 未就绪时没有可归属的加载 ID, 也没有平台错误码.
            if (ready)
            {
                Add(row, "ad_unique_id", data.LoadId);
                Add(row, "code", data.ErrorCode);
                Add(row, "message", data.ErrorMessage);
                AddValue(row, data);
            }
            Send("ls_fail_display", row);
        }

        /// <summary>只使用回调提供的渠道和美元估值, 不用模型输出代替.</summary>
        /// <param name="row">当前事件的参数.</param>
        /// <param name="data">平台回调快照.</param>
        private static void AddValue(Dictionary<string, object> row, AdEventData data)
        {
            if (!string.IsNullOrWhiteSpace(data.Network))
                Add(row, "ad_source", data.Network);
            Add(row, "value", data.ValueUsd);
        }

        /// <summary>省略未知值, 只写入 Firebase 支持的标量.</summary>
        /// <param name="row">目标事件.</param>
        /// <param name="key">参数名.</param>
        /// <param name="value">原始参数值.</param>
        internal static void Add(Dictionary<string, object> row, string key, object value)
        {
            if (value == null)
                return;

            // 单个异常数值可能使 Firebase 拒绝整条记录, 缺失时保留其他可用字段.
            if (value is double number && (double.IsNaN(number) || double.IsInfinity(number)))
            {
                AdsLog.Warn($"分析参数不是有限数值, key={key}, 省略该字段.");
                return;
            }
            if (value is string text && text.Length > 100)
            {
                AdsLog.Warn($"分析参数过长, key={key}, 省略该字段.");
                return;
            }
            row[key] = value is bool || value is int ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : value;
        }

        /// <summary>单条发送异常不影响同一次机会的其他事件.</summary>
        /// <param name="name">事件名.</param>
        /// <param name="row">已转换的参数.</param>
        private void Send(string name, IReadOnlyDictionary<string, object> row)
        {
            try
            {
                this._log(name, row);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"广告事件发送失败, name={name}, 继续处理其他事件. {exception}");
            }
        }
    }
}
