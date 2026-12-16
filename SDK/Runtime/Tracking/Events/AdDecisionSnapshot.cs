using System.Runtime.Serialization;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Tracking.Events
{
    /// <summary>只描述当时的候选, 不代表真实发单.</summary>
    public struct AdCandidate
    {
        public int Tier { get; set; } // 从 1 开始的档位.
        public string AdUnitId { get; set; } // 单元映射.
        public double? FloorUsd { get; set; } // 有效美元底价, 区分零和未知.
        public double? LowerBound { get; set; } // 预测区间下界, 基准或分界无效时为空.
        public string State { get; set; } // 采集时的库存状态.
        public bool IsRetrying { get; set; } // 是否等待退避.
        public long? CacheAgeMs { get; set; } // 就绪库存年龄.
        public string LoadId { get; set; } // 在途或可用库存来源.
    }

    /// <summary>仅详细接收器需要的决策时点快照.</summary>
    [DataContract]
    public sealed class AdDecisionSnapshot
    {
        private AdCandidate[] _candidates; // 按配置顺序冻结的库存.
        [DataMember] public long CapturedUtcMs { get; internal set; } // 观察时刻的 UTC 毫秒.
        [DataMember] public long ThroughSequence { get; internal set; } // 当时可见的最后事件序号.
        [DataMember] public AdModelContext? Context { get; internal set; } // 仅预测前记录实际读取的宿主信息.
        [DataMember] public string ConfigVersion { get; internal set; } // 生效配置版本.
        [DataMember] public string ModelVersion { get; internal set; } // 预测模型版本.
        [DataMember] public bool IsTest { get; internal set; } // 编辑器、开发包或宿主标记的测试流量.
        [DataMember]
        public AdCandidate[] Candidates
        {
            get => (AdCandidate[])this._candidates?.Clone();
            internal set => this._candidates = value;
        }
    }
}
