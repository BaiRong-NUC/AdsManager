using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Decision.Features
{
    /// <summary>仅关联平台提交、展示确认与有效收益, 允许收益早到或迟到.</summary>
    [DataContract]
    internal sealed class ShowLink
    {
        [DataMember] internal string Id; // 展示机会标识.
        [DataMember] internal long Order; // 确认展示时分配的序号, 零表示尚未展示.
        [DataMember] internal string RevenueId; // 收益去重键.
        [DataMember(EmitDefaultValue = false)] internal double Ecpm; // 仅暂存早到的价格, 收益标识用于区分零和未知.

        /// <summary>冻结关联, 避免后台写入时收到新回调.</summary>
        /// <returns>独立副本.</returns>
        internal ShowLink Copy() => (ShowLink)MemberwiseClone();
    }

    /// <summary>只更新同格式推理需要的历史.</summary>
    internal sealed class AdStatistics
    {
        private readonly AdStatisticsSnapshot _state; // 当前格式唯一可变摘要.

        /// <summary>从已验证的存档开始新会话.</summary>
        /// <param name="state">单格式历史.</param>
        internal AdStatistics(AdStatisticsSnapshot state)
        {
            this._state = state;
            this._state.SessionDisplayed = 0;
        }

        /// <summary>跨 UTC 日后重置当日计数.</summary>
        /// <param name="utcMs">事件或读取时间.</param>
        private void AdvanceDay(long utcMs)
        {
            var day = utcMs / 86400000L;
            if (day <= this._state.UtcDay)
                return;
            this._state.UtcDay = day;
            this._state.TodayDisplayed = 0;
        }

        /// <summary>跨日后没有新事件也能读取正确的展示数.</summary>
        /// <param name="utcMs">读取时刻.</param>
        /// <param name="persist">是否用于存盘.</param>
        /// <returns>独立快照.</returns>
        internal AdStatisticsSnapshot Snapshot(long utcMs, bool persist)
        {
            AdvanceDay(utcMs);
            return this._state.Copy(utcMs, persist);
        }

        /// <summary>只接受一次展示和一次可归属收益.</summary>
        /// <param name="item">采集器按序分发的事件.</param>
        /// <returns>是否有需要持久化的变更.</returns>
        internal bool Apply(AdEvent item)
        {
            var data = item.Data;
            if (string.IsNullOrEmpty(data.ShowId))
                return false;

            // 未提交平台的请求不占关联容量, 优先淘汰已经结算的展示.
            var shows = this._state.Shows;
            var link = shows.Find(value => value.Id == data.ShowId);
            if (item.EventType == AdEventType.ShowSubmitted && link == null)
            {
                if (shows.Count >= 128)
                    shows.RemoveAt(Math.Max(0, shows.FindIndex(value => value.Order > 0 && value.RevenueId != null)));
                shows.Add(new ShowLink { Id = data.ShowId });
                return true;
            }
            if (link == null)
                return false;

            // 关闭后保留迟到收益的关联, 展示前失败则丢弃暂存价格.
            switch (item.EventType)
            {
                case AdEventType.ShowFailed when link.Order == 0:
                    return shows.Remove(link);
                case AdEventType.ShowSucceeded when link.Order == 0:
                    AdvanceDay(item.TimestampUtc);
                    link.Order = ++this._state.Displayed;
                    this._state.SessionDisplayed++;
                    this._state.TodayDisplayed++;
                    this._state.LastShowUtcMs = item.TimestampUtc;
                    break;
                case AdEventType.RevenuePaid when link.RevenueId == null:
                    var price = data.RevenueUsd * 1000;
                    if (!(price >= 0 && price <= double.MaxValue) || string.IsNullOrEmpty(data.RevenueId) ||
                        shows.Exists(value => value.RevenueId == data.RevenueId))
                        return false;
                    link.RevenueId = data.RevenueId;
                    link.Ecpm = price.Value;
                    break;
                default:
                    return false;
            }

            // 两个回调中后到的一方完成结算, 以展示顺序为准.
            if (link.Order > 0 && link.RevenueId != null)
            {
                this._state.Paid++;
                var prices = this._state.Prices;
                var index = prices.FindIndex(entry => entry.Key < link.Order);
                prices.Insert(index < 0 ? prices.Count : index, new KeyValuePair<long, double>(link.Order, link.Ecpm));
                link.Ecpm = 0;
                if (prices.Count > 10)
                    prices.RemoveAt(10);
            }
            return true;
        }
    }
}
