using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Decision.Features
{
    /// <summary>一个安装中单一格式的实际发单记录, 与同格式展示序号一起存入统计 v1.</summary>
    [DataContract]
    internal sealed class AdProbeHistory
    {
        internal const long WindowMs = 30 * 60 * 1000L; // 首测按历史回放选用 30 分钟窗口、有效期和最短间隔.
        internal const long DayMs = 24 * 60 * 60 * 1000L; // 按实际发单时刻滚动, 不在 UTC 零点清空.
        private const int DailyLimit = 3; // 美国插屏回放采用每个安装同格式 24 小时最多三次.
        [DataMember(IsRequired = true)] internal List<long> Starts = new List<long>(); // 最近最多三笔真实发单的 UTC 毫秒, 旧到新.
        [DataMember] internal string DecisionId; // 最近一次实际发单的决策键, 用于拒绝重复登记和旧回调.
        [DataMember] internal string Result; // Pending 表示已发单待结束, 其他值记录最近一次结束原因.
        [DataMember] internal long EndOrder; // 上轮结束时最后一笔确认展示的序号.
        [DataMember] internal long NormalShows; // 上轮结束后新增的普通展示次数, 排除复用旧上探库存.
        [DataMember] internal long InvalidUntilUtcMs; // 记录损坏时等待一个完整滚动窗口再使用新额度.
        [DataMember] internal long LastUtcMs; // 上次登记或结束时刻, 时钟倒退期间停用上探.

        internal bool Pending => this.Result == "Pending"; // 发单后至首个机会结束或失效期间.
        internal long? LastStart => this.Starts.Count == 0 ? (long?)null : this.Starts[this.Starts.Count - 1]; // 最近发单时间.

        /// <summary>隔离查询、写盘和后续发单对可变时间列表的访问.</summary>
        /// <returns>包含独立发单列表的频控副本.</returns>
        internal AdProbeHistory Copy()
        {
            var copy = (AdProbeHistory)MemberwiseClone();
            copy.Starts = this.Starts?.ToList();
            return copy;
        }

        /// <summary>验证恢复记录的数量、时间间隔、展示序号及最近一次发单归属.</summary>
        /// <param name="displayed">同一份统计的累计展示数.</param>
        /// <returns>没有残缺或自相矛盾的额度记录时为真.</returns>
        internal bool Valid(long displayed)
        {
            if (this.Starts == null || this.Starts.Count > DailyLimit || this.EndOrder < 0 || this.EndOrder > displayed ||
                this.NormalShows < 0 || this.NormalShows > displayed - this.EndOrder || this.InvalidUntilUtcMs < 0 || this.LastUtcMs < 0)
                return false;

            // 空记录不能带有虚构的发单结果. 真实发单时间必须递增且满足最短间隔.
            if (this.Starts.Count == 0)
                return this.DecisionId == null && this.Result == null && this.EndOrder == 0 && this.NormalShows == 0;
            if (string.IsNullOrWhiteSpace(this.DecisionId) || string.IsNullOrWhiteSpace(this.Result) || this.Starts[0] <= 0)
                return false;
            for (var index = 1; index < this.Starts.Count; index++)
            {
                if (this.Starts[index] <= this.Starts[index - 1] || this.Starts[index] - this.Starts[index - 1] < WindowMs)
                    return false;
            }
            return LastStart <= this.LastUtcMs;
        }

        /// <summary>将当时可见的频控状态投影到选档摘要, 不提前计入本次请求.</summary>
        /// <param name="now">决策输入读取时刻, UTC 毫秒.</param>
        /// <param name="summary">本轮的决策摘要.</param>
        internal void Describe(long now, AdDecisionSummary summary)
        {
            if (now < this.LastUtcMs || now < this.InvalidUntilUtcMs)
                return;
            summary.ProbeCount24H = Count(now);
            summary.SecondsSinceProbe = (now - LastStart) / 1000;
            summary.LastProbeResult = this.Result;
            if (LastStart.HasValue && !Pending)
                summary.NormalShowsSinceProbe = this.NormalShows;
        }

        /// <summary>检查当前滚动窗口, 时间恰好满 24 小时的发单不再占用额度.</summary>
        /// <param name="now">本次检查的 UTC 毫秒.</param>
        /// <returns>仍占额度的发单数.</returns>
        private int Count(long now) => this.Starts.Count(start => now - start < DayMs);

        /// <summary>决策与取得加载权时都要检查频次, 避免重入绕过限制.</summary>
        /// <param name="now">当前 UTC 毫秒.</param>
        /// <returns>拒绝原因, 允许发单时为空.</returns>
        internal string Restriction(long now)
        {
            if (now <= 0 || now < this.LastUtcMs || now < this.InvalidUntilUtcMs)
                return "InvalidHistory";
            if (Pending || now - LastStart < WindowMs)
                return "Cooldown";
            if (Count(now) >= DailyLimit)
                return "DailyLimit";
            if (LastStart.HasValue && this.NormalShows < 3)
                return "NeedNormalShows";
            return null;
        }

        /// <summary>仅在实际发单入口登记一次, 上轮结束后同一决策仍不能重发.</summary>
        /// <param name="id">正式决策标识.</param>
        /// <param name="now">取得加载权后的 UTC 毫秒.</param>
        /// <returns>成功登记本轮发单时为真.</returns>
        internal bool TryStart(string id, long now)
        {
            if (string.IsNullOrWhiteSpace(id) || id == this.DecisionId || Restriction(now) != null)
                return false;

            // 保留最近三条即可计算滚动额度, 跨日与重启均按原始毫秒计算.
            if (this.Starts.Count == DailyLimit)
                this.Starts.RemoveAt(0);
            this.Starts.Add(now);
            this.DecisionId = id;
            this.LastUtcMs = now;
            this.Result = "Pending";
            return true;
        }

        /// <summary>只结束匹配的在途上探, 下次从当前确认序号之后重新积累普通展示.</summary>
        /// <param name="id">正在结束的正式决策标识.</param>
        /// <param name="result">展示结果、失效或退出原因.</param>
        /// <param name="displayed">结束时已确认的累计展示数.</param>
        /// <param name="now">结束时的 UTC 毫秒.</param>
        /// <returns>本次是否改变了频控状态.</returns>
        internal bool Finish(string id, string result, long displayed, long now)
        {
            if (!Pending || id != this.DecisionId)
                return false;
            this.Result = result;
            this.EndOrder = displayed;
            this.NormalShows = 0;
            this.LastUtcMs = Math.Max(now, this.LastUtcMs);
            return true;
        }

        /// <summary>只将上轮结束后新确认的普通展示计入恢复数量.</summary>
        /// <param name="source">实际占用时确定的展示来源.</param>
        internal void Confirm(AdShowSource source)
        {
            if (!Pending && LastStart.HasValue && (source == AdShowSource.Base || source == AdShowSource.Normal))
                this.NormalShows++;
        }
    }
}
