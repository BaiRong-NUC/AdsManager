using System.Runtime.Serialization;

namespace LSFramework.Ads.Decision.Data
{
    /// <summary>供库存与展示会话长期保留的决策来源, 只携带只读标量, 不引用模型、候选或可变配置.</summary>
    [DataContract]
    public sealed class AdDecisionOrigin
    {
        [DataMember] public string Id { get; private set; } // 正式采用后分配的决策 ID, 预测期间为空.
        [DataMember] public string Country { get; private set; } // 读取宿主时的地区代码.
        [DataMember] public string ConfigVersion { get; private set; } // 决策开始时生效的单元配置版本.
        [DataMember] public string PolicyVersion { get; private set; } // 当时生效的策略版本.
        [DataMember] public string ModelVersion { get; private set; } // 当时配置的模型版本.
        [DataMember] public bool IsProbe { get; private set; } // 该决策是否选择上探, 单独加载的基准没有上探动作.

        /// <summary>为当前时点创建独立来源, 后续采用时重新创建, 保留异步备货原状.</summary>
        /// <param name="id">正式决策 ID, 预测期间留空.</param>
        /// <param name="country">规范化地区.</param>
        /// <param name="configVersion">单元配置版本.</param>
        /// <param name="policyVersion">策略版本.</param>
        /// <param name="modelVersion">模型版本.</param>
        /// <param name="isProbe">是否采用上探动作.</param>
        internal AdDecisionOrigin(string id, string country, string configVersion, string policyVersion, string modelVersion, bool isProbe)
        {
            Id = id;
            Country = country;
            ConfigVersion = configVersion;
            PolicyVersion = policyVersion;
            ModelVersion = modelVersion;
            IsProbe = isProbe;
        }
    }
}
