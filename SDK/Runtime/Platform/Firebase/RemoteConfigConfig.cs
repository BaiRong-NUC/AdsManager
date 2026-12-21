using System;
using System.Collections.Generic;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>SDK 托管 Remote Config 默认值、拉取缓存与字段映射的配置.</summary>
    public sealed class RemoteConfigConfig
    {
        /// <summary>Remote Config 默认值, 网络或拉取失败时作为确定性回退.</summary>
        public Dictionary<string, object> Defaults { get; set; } = new Dictionary<string, object>();

        /// <summary>远程配置缓存小时数, 默认沿用旧 SDK 的 12 小时.</summary>
        public int CacheHours { get; set; } = 12;

        /// <summary>等待默认值设置、拉取或激活的最长时间, 小于等于零时关闭超时.</summary>
        public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>生效值到 Firebase 用户属性的映射列表.</summary>
        public List<RemoteConfigField> Fields { get; set; } = new List<RemoteConfigField>();

        /// <summary>成功或回退默认值后调用一次的业务回调.</summary>
        public Action<RemoteConfigSnapshot> OnApplied { get; set; }

        /// <summary>复制初始化时冻结的 Remote Config 配置.</summary>
        /// <returns>默认值和字段映射均与宿主集合隔离的配置副本.</returns>
        internal RemoteConfigConfig Clone()
        {
            // 默认值字典和字段列表在运行中不再读取宿主集合, 避免初始化后被外部修改.
            var defaults = new Dictionary<string, object>(StringComparer.Ordinal);
            if (this.Defaults != null)
            {
                foreach (var pair in this.Defaults)
                    defaults[pair.Key] = pair.Value;
            }

            var fields = new List<RemoteConfigField>();
            if (this.Fields != null)
            {
                foreach (var field in this.Fields)
                    fields.Add(field?.Clone());
            }

            return new RemoteConfigConfig
            {
                Defaults = defaults,
                CacheHours = this.CacheHours,
                FetchTimeout = this.FetchTimeout,
                Fields = fields,
                OnApplied = this.OnApplied
            };
        }
    }
}
