using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Tracking.Events
{
    /// <summary>正式选档时可上报的标量摘要, 独立于按需采集的完整候选快照.</summary>
    public sealed class AdDecisionSummary
    {
        // 记录决策开始时的配置, 异步预测结束后仍使用原始时刻和国家.
        public long? DecisionTimeMs { get; set; } // 开始读取输入的 UTC 毫秒时间戳.
        public string DecisionCountry { get; set; } // 决策使用的国家或地区代码, 未知为 UNKNOWN.
        public string PolicyVersion { get; set; } // 生效的策略版本.
        public string ConfigVersion { get; set; } // 生效的单元与价格分界配置版本.
        public string ModelVersion { get; set; } // 决策开始时配置的模型版本.

        // 常规推荐和上探候选分别记录, 最终采用的目标仍由 AdEventData.TargetTier 保存.
        public double? ReferenceEcpm { get; set; } // 优先为预测价 P, 仅常规降级时可取最近已结算价.
        public AdTier? NormalTier { get; set; } // 预测后冻结的常规档 N, 上探失败时的唯一后备梯度.
        public double? ProbeMultiplier { get; set; } // 本轮评估上探时使用的倍率.
        public double? ProbeEcpm { get; set; } // 使用末次实收 C 乘以倍率得到的判定价 S.
        public AdTier? ProbeTier { get; set; } // 提档判定价对应的候选档.
        public bool IsProbe { get; set; } // 是否正式选择上探, 实际发单另看加载事件.

        // 仅保留当时可见的同格式历史, 缺失和待结算的数据留空.
        public double? LatestEcpm { get; set; } // 最新确认展示自身的实收 C, 待结算时不借用之前的价格.
        public double? SecondEcpm { get; set; } // 倒数第二笔已结算价格.
        public double? ThirdEcpm { get; set; } // 倒数第三笔已结算价格.
        public long? WindowMs { get; set; } // 最近三次确认展示的首尾时间差, 单位为毫秒.
        public double? DecayRate { get; set; } // 三次连续展示的累计跌幅, 以比例表示.
        public int? DeclineCount { get; set; } // 从最新一笔向前连续降价的次数.
        public bool? BaseReady { get; set; } // 决策时基准是否可用, 未检查时为空.
        public int? ProbeCount24H { get; set; } // 决策前滚动 24 小时同格式上探发单次数.
        public long? SecondsSinceProbe { get; set; } // 距上次同格式上探发单的秒数.
        public long? NormalShowsSinceProbe { get; set; } // 上轮上探结束后已确认的普通展示数.
        public string LastProbeResult { get; set; } // 上一次上探的结果分类.

        /// <summary>复制标量和只读字符串, 隔离调用方及各接收器对同一轮数据的修改.</summary>
        /// <returns>可独立修改的决策摘要副本.</returns>
        internal AdDecisionSummary Copy() => (AdDecisionSummary)MemberwiseClone();

        /// <summary>只把归因用的少量标量交给库存与展示, 不保留可变的选档摘要.</summary>
        /// <param name="id">已采用的决策 ID, 等待预测期间为空.</param>
        /// <returns>当前轮次的不可变来源.</returns>
        internal AdDecisionOrigin FreezeOrigin(string id)
        {
            return new AdDecisionOrigin(id, DecisionCountry, ConfigVersion, PolicyVersion, ModelVersion, IsProbe);
        }
    }

    /// <summary>只描述当时的候选, 不代表真实发单.</summary>
    public struct AdCandidate
    {
        public int Tier { get; set; } // 从 1 开始的档位.
        public string AdUnitId { get; set; } // 单元映射.
        public double? FloorUsd { get; set; } // 有效美元底价, 区分零和未知.
        public double? LowerBound { get; set; } // 预测区间下界, 基准或分界无效时为空.
        public string State { get; set; } // 采集时的库存状态.
        public bool IsRetrying { get; set; } // 是否等待退避.
        public bool IsDisabled { get; set; } // 该单元是否因配置错误停用.
        public bool CanRequest { get; set; } // 本地空闲且未被退避、禁用、重试上限或排队补货阻挡.
        public long? CacheAgeMs { get; set; } // 就绪库存年龄.
        public string LoadId { get; set; } // 在途或可用库存来源.
    }

    /// <summary>选档时点的只读快照, 完整明细和紧凑上报共用库存观测与输入.</summary>
    [DataContract]
    public sealed class AdDecisionSnapshot
    {
        private AdCandidate[] _candidates; // 按配置顺序冻结的库存.
        private AdShowRecord[] _recentShows; // 预测前可见的三次确认展示, 收益未到也保留原位置.
        [DataMember] public long CapturedUtcMs { get; internal set; } // 观察时刻的 UTC 毫秒.
        [DataMember] public long ThroughSequence { get; internal set; } // 当时可见的最后事件序号.
        [DataMember] public AdModelContext? Context { get; internal set; } // 仅预测前记录实际读取的宿主信息.
        [DataMember] public AdTierModelInput ModelInput { get; internal set; } // 实际交给模型的 19 项只读特征.
        [DataMember] public string PolicyVersion { get; internal set; } // 当前时点的策略版本.
        [DataMember] public string ConfigVersion { get; internal set; } // 生效配置版本.
        [DataMember] public string ModelVersion { get; internal set; } // 预测模型版本.
        [DataMember] public bool IsTest { get; internal set; } // 编辑器、开发包或宿主标记的测试流量.
        [DataMember]
        public AdShowRecord[] RecentShows
        {
            get => (AdShowRecord[])this._recentShows?.Clone();
            internal set => this._recentShows = value;
        }

        [DataMember]
        public AdCandidate[] Candidates
        {
            get => (AdCandidate[])this._candidates?.Clone();
            internal set => this._candidates = value;
        }
    }
}
