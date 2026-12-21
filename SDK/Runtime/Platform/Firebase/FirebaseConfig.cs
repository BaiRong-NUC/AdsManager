using System;
using System.Collections.Generic;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>SDK 托管 Firebase App、Analytics、Remote Config 与 Crashlytics 的配置.</summary>
    public sealed class FirebaseConfig
    {
        /// <summary>等待依赖检查完成的最长时间, 小于等于零时关闭超时; 迟到成功仍只更新状态.</summary>
        public TimeSpan DependencyTimeout { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>Crashlytics 初始化选项.</summary>
        public CrashlyticsConfig Crashlytics { get; set; } = new CrashlyticsConfig();

        /// <summary>首次版本写入选项.</summary>
        public FirstVersionConfig FirstVersion { get; set; } = new FirstVersionConfig();

        /// <summary>Firebase 就绪时读取一次并写入的用户属性集合, 以属性名为键.</summary>
        public Func<IReadOnlyDictionary<string, string>> InitialUserProperties { get; set; }

        /// <summary>Remote Config 默认值、缓存、字段属性映射与业务回调.</summary>
        public RemoteConfigConfig RemoteConfig { get; set; } = new RemoteConfigConfig();

        /// <summary>复制初始化时冻结的 Firebase 配置.</summary>
        /// <returns>嵌套配置和集合均与宿主对象隔离的配置副本.</returns>
        internal FirebaseConfig Clone()
        {
            return new FirebaseConfig
            {
                DependencyTimeout = this.DependencyTimeout,
                Crashlytics = this.Crashlytics?.Clone() ?? new CrashlyticsConfig(),
                FirstVersion = this.FirstVersion?.Clone() ?? new FirstVersionConfig(),
                InitialUserProperties = this.InitialUserProperties,
                RemoteConfig = this.RemoteConfig?.Clone() ?? new RemoteConfigConfig()
            };
        }
    }
}
