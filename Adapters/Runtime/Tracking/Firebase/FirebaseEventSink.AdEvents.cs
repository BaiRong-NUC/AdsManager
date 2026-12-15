using System;
using System.Collections.Generic;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Adapters.Runtime.Tracking.Firebase
{
    public sealed partial class FirebaseEventSink
    {
        private readonly Action<AdEvent, IReadOnlyDictionary<string, object>> _impression; // 游戏已有收益入口, 空时使用旧协议.

        /// <summary>仅在没有其他收益上报路径时启用, 让四个 MAX 点位共用一个发送方法.</summary>
        /// <param name="log">已检查授权的事件出口, 可绑定 Unity Firebase 或游戏已有方法.</param>
        /// <returns>同时负责新增事件和 MAX 展示收益的接收器.</returns>
        public static FirebaseEventSink CreateMax(Action<string, IReadOnlyDictionary<string, object>> log)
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
            });
        }

        /// <summary>启用数据组协议, 游戏只在原收益入口合并新增字段.</summary>
        /// <param name="log">三个新增事件的授权转发入口.</param>
        /// <param name="impression">接收收益事实和待合并字段, 包括无法归属的收益.</param>
        public FirebaseEventSink(Action<string, IReadOnlyDictionary<string, object>> log,
            Action<AdEvent, IReadOnlyDictionary<string, object>> impression) : this(log)
        {
            this._impression = impression ?? throw new ArgumentNullException(nameof(impression));
        }

        /// <summary>按内部终态选择事件, 跳过样本、退避登记和业务拦截.</summary>
        /// <param name="item">已绑定实际库存及展示上下文的事件.</param>
        private void TrackAdEvent(AdEvent item)
        {
            var data = item.Data;
            switch (item.EventType)
            {
                case AdEventType.LoadRequested:
                case AdEventType.LoadSucceeded:
                case AdEventType.LoadFailed:
                    TrackLoad(item);
                    break;
                case AdEventType.ShowRejected when data.RejectReason == AdRejectReason.NoInventory:
                case AdEventType.ShowFailed:
                    TrackFailure(item);
                    break;
                case AdEventType.RevenuePaid:
                case AdEventType.RevenueUnmatched:
                    // 不在此调用 LogEvent, 无法归属时也保留原收益事实.
                    var extra = new Dictionary<string, object>();
                    if (item.EventType == AdEventType.RevenuePaid)
                    {
                        Add(extra, "ad_unique_id", data.LoadId);
                        Add(extra, "flag", data.ShowContext?.Flag);
                    }
                    this._impression(item, extra);
                    break;
            }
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
                Add(row, "predicted_value", data.PredictedEcpm);
                Send("ls_ad_request", row);
                return;
            }

            // 成功只记录平台估值, 失败独立记录同一单元的连续失败次数.
            var success = item.EventType == AdEventType.LoadSucceeded;
            Add(row, "success", success);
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
    }
}
