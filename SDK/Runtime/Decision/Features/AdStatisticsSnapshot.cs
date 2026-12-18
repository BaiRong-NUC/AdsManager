using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Decision.Features
{
    /// <summary>单格式推理摘要, 只持久化跨会话需要的值.</summary>
    [DataContract]
    public sealed class AdStatisticsSnapshot
    {
        internal const int ShowWindow = 3; // 上探判定需要连续的三次同格式确认展示.
        [DataMember(IsRequired = true)] internal int Version = 3; // v3 独立保存确认展示和已结算价格.
        [DataMember(IsRequired = true)] public AdFormat Format { get; internal set; } // 所属格式.
        [DataMember] internal long UtcDay; // 今日计数所属 UTC 日.
        [DataMember] public long TodayDisplayed { get; internal set; } // 今日确认展示数.
        [DataMember] public long Paid { get; internal set; } // 已确认展示并取得有效收益的笔数.
        [DataMember] public long? LastShowUtcMs { get; internal set; } // 最近确认展示时间.
        [DataMember] internal long Displayed; // 累计展示序号, 用于迟到收益排序.
        [DataMember] internal List<KeyValuePair<long, double>> Prices = new List<KeyValuePair<long, double>>(); // 按展示倒序保存的美元 eCPM.
        [DataMember] internal List<ShowLink> Shows = new List<ShowLink>(); // 仅供恢复关联和去重.
        [DataMember(Name = "RecentShows")] internal List<AdShowRecord> Confirmed = new List<AdShowRecord>(); // 包含待结算的展示.
        public IReadOnlyList<AdShowRecord> RecentShows => this.Confirmed.AsReadOnly(); // 最近三笔确认展示, 最新在前.
        public long SessionDisplayed { get; internal set; } // 本次运行确认展示数.
        public long CapturedUtcMs { get; internal set; } // 读取快照的时间.
        public IReadOnlyList<double> RecentEcpm => this.Prices.Select(entry => entry.Value).ToArray(); // 最新价格在前.

        /// <summary>旧文件仅迁移可确定的计数, 单元窗口缺少跨单元展示顺序.</summary>
        [DataContract]
        private sealed class LegacyCounts
        {
            [DataMember] internal long Displayed { get; set; } // 旧展示数.
            [DataMember] internal long Paid { get; set; } // 旧收益笔数.
            [DataMember] internal long? LastShowUtcMs { get; set; } // 旧最近展示时间.
        }

        [DataMember(EmitDefaultValue = false)] private LegacyCounts Today { get; set; } // 旧版当日计数.
        [DataMember(EmitDefaultValue = false)] private LegacyCounts Lifetime { get; set; } // 旧版累计计数.

        /// <summary>读取旧文件后释放旧结构, 下一次保存只写新字段.</summary>
        /// <param name="context">序列化框架上下文.</param>
        [OnDeserialized]
        private void RestoreLegacy(StreamingContext context)
        {
            // v2 只有价格而没有逐笔展示时间. 早到收益按旧单位还原, 到达时间仍为未知.
            if (this.Version == 2 && this.Shows != null)
            {
                foreach (var link in this.Shows)
                {
                    if (link == null)
                        continue;
                    if (link.Order == 0 && link.RevenueId != null)
                        link.RevenueUsd = link.Ecpm / 1000;
                    link.Ecpm = 0;
                }
                this.Confirmed = new List<AdShowRecord>();
                this.Version = 3;
                return;
            }

            if (this.Version != 1 || Lifetime == null || Today == null)
                return;

            // 旧版按收益回调计数, 保留历史笔数, 新回调需要展示确认.
            this.Displayed = Lifetime.Displayed;
            Paid = Lifetime.Paid;
            LastShowUtcMs = Lifetime.LastShowUtcMs;
            TodayDisplayed = Today.Displayed;
            this.Prices = new List<KeyValuePair<long, double>>();
            this.Shows = new List<ShowLink>();
            this.Confirmed = new List<AdShowRecord>();
            Today = Lifetime = null;
            this.Version = 3;
        }

        /// <summary>拒绝错误格式、损坏的窗口或不支持的版本.</summary>
        /// <param name="format">期望格式.</param>
        /// <returns>能否安全恢复.</returns>
        internal bool Valid(AdFormat format)
        {
            // 旧窗口可以为空. 已结算价格和关联记录都必须属于当前格式的有效展示序列.
            if (this.Version != 3 || Format != format || Paid < 0 || this.Displayed < 0 || TodayDisplayed < 0 ||
                this.Prices == null || this.Prices.Count > 10 || this.Shows == null || this.Shows.Count > 128 ||
                this.Confirmed == null || this.Confirmed.Count > ShowWindow)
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
            copy.Shows = persist ? this.Shows.Select(link => link.Copy()).ToList() : new List<ShowLink>();
            return copy;
        }
    }
}
