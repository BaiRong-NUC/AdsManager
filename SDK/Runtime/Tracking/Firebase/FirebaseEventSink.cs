using System;
using System.Collections.Generic;
using System.Globalization;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Firebase
{
    /// <summary>自动上报选档、快照、加载请求、加载结果、展示机会、展示失败和收益. 游戏业务事件由宿主主动发送.</summary>
    public sealed partial class FirebaseEventSink : ICompactSnapshotSink, IBannerRevenueSink
    {
        private readonly Action<string, IReadOnlyDictionary<string, object>> _log; // 统一事件输出.

        internal Action<IReadOnlyDictionary<string, object>> AdditionalRevenue { private get; set; } // 可选补充出口, 不重复提交标准收益.

        /// <summary>为七个广告点位绑定同一个发送入口, 包括已归属的 MAX 收益.</summary>
        /// <param name="log">每次投递时检查授权的发送方法, 测试时绑定本地接收器.</param>
        public FirebaseEventSink(Action<string, IReadOnlyDictionary<string, object>> log)
        {
            this._log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>按广告生命周期映射 SDK 点位, 展示提交由展示机会的状态记录.</summary>
        /// <param name="item">已绑定实际库存及展示上下文的事件.</param>
        public void Track(AdEvent item)
        {
            // 一次正式选档生成同键的决策和快照. 只有真实加载和可归属的收益产生对应远程记录.
            switch (item.EventType)
            {
                case AdEventType.DecisionSelected:
                    TrackDecision(item);
                    break;
                case AdEventType.LoadRequested:
                case AdEventType.LoadSucceeded:
                case AdEventType.LoadFailed:
                    TrackLoad(item);
                    break;
                case AdEventType.RevenuePaid:
                    TrackRevenue(item);
                    break;
                default:
                    // 只有六种展示状态会映射为机会. 库存维护、发奖和未归属收益只在内部记录.
                    TrackOpportunity(item);
                    break;
            }
        }

        /// <summary>只记录已展示的 Banner 收入. Banner 没有全屏决策和加载键, 不生成虚构的关联信息.</summary>
        /// <param name="adUnitId">实际 Banner 单元.</param>
        /// <param name="placement">创建时配置的 Banner 版位.</param>
        /// <param name="network">实际渠道.</param>
        /// <param name="usd">单次美元收入.</param>
        public void TrackBannerRevenue(string adUnitId, string placement, string network, double usd)
        {
            if (string.IsNullOrWhiteSpace(adUnitId) || !(usd >= 0 && usd <= double.MaxValue))
                return;
            var row = new Dictionary<string, object>
            {
                ["ad_platform"] = "AppLovin",
                ["ad_format"] = "BANNER",
                ["ad_unit_name"] = adUnitId,
                ["currency"] = "USD",
                ["value"] = usd
            };
            Add(row, "ad_source", network);
            Add(row, "placement", placement);
            Send("ad_impression", row);
            AdditionalRevenue?.Invoke(row);
        }

        /// <summary>一次已归属的 MAX 收益对应一条 ad_impression, 金额使用实际回调的单次美元值.</summary>
        /// <param name="item">包含原展示与库存来源的收益事件.</param>
        private void TrackRevenue(AdEvent item)
        {
            var data = item.Data;
            if (!(data.RevenueUsd >= 0 && data.RevenueUsd <= double.MaxValue))
                return;

            // 迟到收益只读原展示的上下文和真实加载键, 避免使用下一轮的单元或版位.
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
            Add(row, "decision_id", data.DecisionId);
            Add(row, "load_decision_id", data.LoadDecisionId);
            Add(row, "show_id", data.ShowId);
            Add(row, "revenue_id", data.RevenueId);
            Add(row, "ad_unique_id", data.LoadId);
            Add(row, "flag", data.ShowContext?.Flag);

            // 同一版位可对应多种激励用途, 插屏收益跳过这项参数.
            var rewardType = data.ShowContext?.RewardType;
            if (item.Format == AdFormat.REWARDED && !string.IsNullOrWhiteSpace(rewardType))
                Add(row, "reward_type", rewardType);
            Send("ad_impression", row);
            AdditionalRevenue?.Invoke(row);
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
                Add(row, "decision_id", data.LoadDecisionId);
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
                Add(row, "load_decision_id", data.LoadDecisionId);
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
