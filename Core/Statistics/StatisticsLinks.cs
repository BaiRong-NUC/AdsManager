using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Statistics
{
    [DataContract]
    internal sealed class LoadLink
    {
        [DataMember] internal string Id; // 真实加载 ID.
        [DataMember] internal AdTier Tier; // 发单档位.
        [DataMember] internal bool? Loaded; // 空值表示等待结果.
        [DataMember] internal bool Finished; // 过期或实际使用后不重复结算.

        /// <summary>复制加载关联.</summary>
        /// <returns>写盘副本.</returns>
        internal LoadLink Copy() => (LoadLink)MemberwiseClone();
    }

    [DataContract]
    internal sealed class ShowLink
    {
        [DataMember] internal string Id; // 原业务机会 ID.
        [DataMember] internal string Placement; // 请求时的业务版位.
        [DataMember] internal AdTier? Target; // 原目标档位.
        [DataMember] internal AdTier? Actual; // 提交后固定的实际档位.
        [DataMember] internal string Unit; // 实际提交单元.
        [DataMember] internal string LoadId; // 原库存来源.
        [DataMember] internal bool Displayed; // 已确认展示.
        [DataMember] internal bool Failed; // 已拦截或展示前失败.
        [DataMember] internal bool Rewarded; // 已收到有效奖励.
        [DataMember] internal string RevenueId; // 已归属收益的去重键.
        [DataMember] internal double? Usd; // 尚未收到时为空.
        internal bool IsFallback => Target.HasValue && Target != AdTier.Base && Actual == AdTier.Base; // 已知目标降到基准.

        /// <summary>复制展示关联.</summary>
        /// <returns>写盘副本.</returns>
        internal ShowLink Copy() => (ShowLink)MemberwiseClone();
    }
}
