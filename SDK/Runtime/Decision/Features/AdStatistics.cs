using System.Collections.Generic;
using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;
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
        [DataMember(EmitDefaultValue = false)] internal double? RevenueUsd; // 仅暂存早于展示确认的原始收入.
        [DataMember(EmitDefaultValue = false)] internal long? RevenueUtcMs; // 暂存早到收益的时间.
        [DataMember(EmitDefaultValue = false)] internal AdShowSource Source; // 提交展示时绑定的动作.

        /// <summary>冻结关联, 避免后台写入时收到新回调.</summary>
        /// <returns>独立副本.</returns>
        internal ShowLink Copy() => (ShowLink)MemberwiseClone();
    }

    /// <summary>只更新同格式推理需要的历史.</summary>
    internal sealed class AdStatistics
    {
        private readonly AdStatisticsSnapshot _state; // 当前格式唯一可变摘要.
        internal AdStatisticsSnapshot State => this._state; // 仅供持有格式锁的统计接收器更新发单和结束记录.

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
                {
                    // 保护最近三笔的去重键和待结算入口, 其余关联优先淘汰已经结算的记录.
                    var oldest = this._state.Displayed - AdStatisticsSnapshot.ShowWindow;
                    var index = shows.FindIndex(value => value.Order > 0 && value.Order <= oldest && value.RevenueId != null);
                    shows.RemoveAt(index >= 0 ? index : shows.FindIndex(value => value.Order == 0 || value.Order <= oldest));
                }
                shows.Add(new ShowLink { Id = data.ShowId, Source = data.ShowSource ?? AdShowSource.Unknown });
                return true;
            }
            if (link == null)
                return false;

            // 已确认展示继续等待迟到收益. 未确认即关闭或失败时清除关联, 避免无效会话挤占待结算容量.
            switch (item.EventType)
            {
                case AdEventType.ShowClosed when link.Order == 0:
                case AdEventType.ShowFailed when link.Order == 0:
                    return shows.Remove(link);
                case AdEventType.ShowSucceeded when link.Order == 0:
                    AdvanceDay(item.TimestampUtc);
                    link.Order = ++this._state.Displayed;
                    this._state.SessionDisplayed++;
                    this._state.TodayDisplayed++;
                    this._state.Probe.Confirm(link.Source);
                    this._state.LastShowUtcMs = item.TimestampUtc;
                    // 确认即占位, 即使收益尚未到达也不能跳过本次展示选取更早的价格.
                    var recent = this._state.Confirmed;
                    recent.Insert(0, new AdShowRecord
                    {
                        ShowId = link.Id,
                        Order = link.Order,
                        DisplayedUtcMs = item.TimestampUtc,
                        Source = link.Source
                    });
                    if (recent.Count > AdStatisticsSnapshot.ShowWindow)
                        recent.RemoveAt(AdStatisticsSnapshot.ShowWindow);
                    break;
                case AdEventType.RevenuePaid when link.RevenueId == null:
                    if (!(data.Ecpm >= 0 && data.Ecpm <= double.MaxValue) || string.IsNullOrEmpty(data.RevenueId) ||
                        shows.Exists(value => value.RevenueId == data.RevenueId))
                        return false;
                    link.RevenueId = data.RevenueId;
                    link.RevenueUsd = data.RevenueUsd;
                    link.RevenueUtcMs = item.TimestampUtc;
                    break;
                default:
                    return false;
            }

            // 两个回调中后到的一方完成结算, 以展示顺序为准.
            if (link.Order > 0 && link.RevenueUsd is { } revenueUsd)
                Settle(link, revenueUsd);
            return true;
        }

        /// <summary>按原序号补齐仍在三笔窗口内的展示, 独立更新已结算价格序列.</summary>
        /// <param name="link">展示和收益均已确认且尚未计收的关联.</param>
        /// <param name="revenueUsd">已验证的单次实际美元收益, 包括零.</param>
        private void Settle(ShowLink link, double revenueUsd)
        {
            // 窗口外的迟到收益只参与累计计数和最近十价, 不会挤掉新展示.
            var recent = this._state.Confirmed;
            var position = recent.FindIndex(entry => entry.ShowId == link.Id);
            if (position >= 0)
            {
                var record = recent[position];
                record.RevenueUsd = revenueUsd;
                record.RevenueUtcMs = link.RevenueUtcMs;
                recent[position] = record;
            }

            // 只保留去重键, 早到收益暂存区在本次结算后释放.
            this._state.Paid++;
            var prices = this._state.Prices;
            var index = prices.FindIndex(entry => entry.Key < link.Order);
            prices.Insert(index < 0 ? prices.Count : index, new KeyValuePair<long, double>(link.Order, revenueUsd * 1000));
            if (prices.Count > 10)
                prices.RemoveAt(10);
            link.RevenueUsd = null;
            link.RevenueUtcMs = null;
        }
    }
}
