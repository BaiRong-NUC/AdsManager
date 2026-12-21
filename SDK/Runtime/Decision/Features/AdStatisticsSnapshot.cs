using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Decision.Features
{
    /// <summary>单格式推理摘要, 只持久化跨会话需要的值.</summary>
    [DataContract]
    public sealed class AdStatisticsSnapshot : IAdModelHistory
    {
        private const int CurrentVersion = 1; // 每种广告格式的本地统计存档版本.
        internal const int ShowWindow = 3; // 上探判定需要连续的三次同格式确认展示.
        [DataMember(Name = "Version", IsRequired = true)] private int _version = CurrentVersion; // 保存和恢复共用同一版本号.
        [DataMember(IsRequired = true)] public AdFormat Format { get; internal set; } // 所属格式.
        [DataMember] internal long UtcDay; // 今日计数所属 UTC 日.
        [DataMember] public long TodayDisplayed { get; internal set; } // 今日确认展示数.
        [DataMember] public long Paid { get; internal set; } // 已确认展示并取得有效收益的笔数.
        [DataMember] public long? LastShowUtcMs { get; internal set; } // 最近确认展示时间.
        [DataMember] internal long Displayed; // 累计展示序号, 用于迟到收益排序.
        [DataMember] internal AdProbeHistory Probe = new AdProbeHistory(); // 真实上探发单和上轮结束状态, 与展示序号共同保存.
        [DataMember(IsRequired = true)] internal List<KeyValuePair<long, double>> Prices = new List<KeyValuePair<long, double>>(); // 按展示倒序保存的美元 eCPM.
        [DataMember(IsRequired = true)] internal List<ShowLink> Shows = new List<ShowLink>(); // 仅供恢复关联和去重.
        [DataMember(Name = "RecentShows", IsRequired = true)] internal List<AdShowRecord> Confirmed = new List<AdShowRecord>(); // 包含待结算的展示.
        public IReadOnlyList<AdShowRecord> RecentShows => this.Confirmed.AsReadOnly(); // 最近三笔确认展示, 最新在前.
        public long SessionDisplayed { get; internal set; } // 本次运行确认展示数.
        public long CapturedUtcMs { get; internal set; } // 读取快照的时间.
        public IReadOnlyList<double> RecentEcpm => this.Prices.Select(entry => entry.Value).ToArray(); // 最新价格在前.

        // 模型只读视图复用当前快照, 不复制价格数组或重新采样存档.
        bool IAdModelHistory.LatestPending => this.Confirmed.Count > 0 && !this.Confirmed[0].IsSettled;
        IReadOnlyList<KeyValuePair<long, double>> IAdModelHistory.Prices => this.Prices;

        /// <summary>拒绝错误格式、损坏的窗口或不支持的版本.</summary>
        /// <param name="format">期望格式.</param>
        /// <returns>能否安全恢复.</returns>
        internal bool Valid(AdFormat format)
        {
            // 每次确认展示立即占位, 因此窗口长度应与累计展示数相符, 即使部分收益仍待结算.
            if (this._version != CurrentVersion || Format != format || Paid < 0 || this.Displayed < 0 || TodayDisplayed < 0 ||
                this.Prices == null || this.Prices.Count > 10 || this.Shows == null || this.Shows.Count > 128 ||
                this.Confirmed == null || this.Confirmed.Count != Math.Min(this.Displayed, ShowWindow))
                return false;
            if (this.Prices.Any(entry => entry.Key <= 0 || entry.Key > this.Displayed || !(entry.Value >= 0 && entry.Value <= double.MaxValue)))
                return false;

            // 展示序号在确认时才分配, 因此多条待确认记录可同时使用零序号.
            var orders = new HashSet<long>();
            var ids = new HashSet<string>();
            foreach (var link in this.Shows)
            {
                if (string.IsNullOrEmpty(link?.Id) || !ids.Add(link.Id) || link.Order < 0 || link.Order > this.Displayed ||
                    (link.Order > 0 && !orders.Add(link.Order)) ||
                    (link.RevenueUsd.HasValue && !(link.RevenueUsd >= 0 && link.RevenueUsd * 1000 <= double.MaxValue)))
                    return false;
            }

            // 三笔窗口必须连续且与去重关联相符, 避免损坏的存档把未结算展示误判为已结算.
            for (var index = 0; index < this.Confirmed.Count; index++)
            {
                var entry = this.Confirmed[index];
                var link = this.Shows.Find(value => value.Id == entry.ShowId);
                if (link == null || link.Order <= 0 || link.Order != entry.Order || entry.Order != this.Displayed - index ||
                    entry.IsSettled != (link.RevenueId != null) || (entry.IsSettled && !(entry.Ecpm >= 0 && entry.Ecpm <= double.MaxValue)))
                    return false;
            }
            return true;
        }

        /// <summary>在锁内冻结快照, 仅持久化时复制回调关联.</summary>
        /// <param name="utcMs">读取时刻.</param>
        /// <param name="persist">是否用于存盘.</param>
        /// <returns>不受后续回调影响的独立副本.</returns>
        internal AdStatisticsSnapshot Copy(long utcMs, bool persist)
        {
            var copy = (AdStatisticsSnapshot)MemberwiseClone();
            copy.CapturedUtcMs = utcMs;
            copy.SessionDisplayed = persist ? 0 : SessionDisplayed;
            copy.Prices = this.Prices.ToList();
            copy.Confirmed = this.Confirmed.ToList();
            copy.Probe = this.Probe?.Copy();
            copy.Shows = persist ? this.Shows.Select(link => link.Copy()).ToList() : new List<ShowLink>();
            return copy;
        }
    }
}
