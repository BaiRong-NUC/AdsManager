using System;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>Remote Config 生效值到 Firebase 用户属性的映射.</summary>
    public sealed class RemoteConfigField
    {
        /// <summary>Remote Config 键名.</summary>
        public string Key { get; set; }

        /// <summary>写入的用户属性名, 留空时沿用 Key.</summary>
        public string PropertyName { get; set; }

        /// <summary>可选的最终值归一化函数, 返回空值时不写入该属性.</summary>
        public Func<RemoteConfigValue, string> Normalize { get; set; }

        /// <summary>复制初始化时冻结的字段映射.</summary>
        /// <returns>与宿主对象不再共享引用的字段副本.</returns>
        internal RemoteConfigField Clone()
        {
            return new RemoteConfigField
            {
                Key = this.Key,
                PropertyName = this.PropertyName,
                Normalize = this.Normalize
            };
        }
    }
}
