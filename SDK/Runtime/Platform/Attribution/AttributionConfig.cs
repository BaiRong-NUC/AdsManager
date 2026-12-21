using System;
using System.Collections.Generic;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Platform.Attribution
{
    /// <summary>SDK 托管归因平台初始化、归因回调与初始用户属性的配置.</summary>
    public sealed class AttributionConfig
    {
        /// <summary>归因平台应用标识, 为空时记录错误并跳过初始化.</summary>
        public string AppToken { get; set; }

        /// <summary>归因平台运行环境, 默认 Production.</summary>
        public AttributionEnvironment Environment { get; set; } = AttributionEnvironment.Production;

        /// <summary>归因平台日志级别.</summary>
        public AttributionLogLevel LogLevel { get; set; } = AttributionLogLevel.Info;

        /// <summary>是否在归因中启用成本数据.</summary>
        public bool CostDataEnabled { get; set; }

        /// <summary>Firebase 就绪时读取一次并写入的归因初始用户属性.</summary>
        public Func<IReadOnlyDictionary<string, string>> InitialUserProperties { get; set; }

        /// <summary>归因字段到 Firebase 用户属性的映射列表.</summary>
        public List<AttributionUserPropertyBinding> UserPropertyBindings { get; set; } = new List<AttributionUserPropertyBinding>();

        /// <summary>由游戏配置将业务名称和数值映射到唯一事件 Token, 未配置的业务返回空值.</summary>
        public Func<string, int, string> ResolveEventToken { get; set; }

        /// <summary>本进程首次非空归因到达时调用一次的业务回调.</summary>
        public Action<AttributionInfo> OnAttribution { get; set; }

        /// <summary>复制初始化时冻结的归因配置.</summary>
        /// <returns>回调委托保持不变, 映射列表与宿主集合隔离的配置副本.</returns>
        internal AttributionConfig Clone()
        {
            // 归因映射在初始化后不再读取宿主列表, 避免运行中替换绑定.
            var bindings = new List<AttributionUserPropertyBinding>();
            if (this.UserPropertyBindings != null)
            {
                foreach (var binding in this.UserPropertyBindings)
                    bindings.Add(binding?.Clone());
            }

            return new AttributionConfig
            {
                AppToken = this.AppToken,
                Environment = this.Environment,
                LogLevel = this.LogLevel,
                CostDataEnabled = this.CostDataEnabled,
                InitialUserProperties = this.InitialUserProperties,
                UserPropertyBindings = bindings,
                ResolveEventToken = this.ResolveEventToken,
                OnAttribution = this.OnAttribution
            };
        }
    }
}
