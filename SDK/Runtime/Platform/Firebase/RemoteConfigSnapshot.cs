using System;
using System.Collections.Generic;
using System.Globalization;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>Remote Config 成功拉取或回退默认值后的不可变快照.</summary>
    public sealed class RemoteConfigSnapshot
    {
        private readonly Dictionary<string, RemoteConfigValue> _values; // 配置键到统一标量视图的只读副本.

        /// <summary>复制配置值并记录本次是否发生降级.</summary>
        /// <param name="values">生效配置值集合.</param>
        /// <param name="isFallback">是否因失败或无网络回退到默认值.</param>
        /// <param name="failureReason">降级原因, 成功时为空.</param>
        internal RemoteConfigSnapshot(IReadOnlyDictionary<string, RemoteConfigValue> values, bool isFallback, string failureReason)
        {
            this._values = values == null
                ? new Dictionary<string, RemoteConfigValue>(StringComparer.Ordinal)
                : new Dictionary<string, RemoteConfigValue>(values, StringComparer.Ordinal);
            this.IsFallback = isFallback;
            this.FailureReason = failureReason;
        }

        /// <summary>本次快照是否来自默认值回退.</summary>
        public bool IsFallback { get; }

        /// <summary>回退原因, 成功取得远程配置时为空.</summary>
        public string FailureReason { get; }

        /// <summary>检查快照是否包含指定键.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <returns>包含该键时为 true.</returns>
        public bool ContainsKey(string key) => key != null && this._values.ContainsKey(key);

        /// <summary>读取指定键的四种标量视图, 缺失时返回默认结构.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <returns>配置值视图.</returns>
        public RemoteConfigValue GetValue(string key)
        {
            return key != null && this._values.TryGetValue(key, out var value) ? value : default;
        }

        /// <summary>读取字符串配置值.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <param name="defaultValue">配置缺失或为空字符串时的返回值.</param>
        /// <returns>生效的字符串值.</returns>
        public string GetString(string key, string defaultValue = "")
        {
            var value = this.GetValue(key).StringValue;
            return string.IsNullOrEmpty(value) ? defaultValue : value;
        }

        /// <summary>读取整数配置值, 先按字符串视图解析以保留真实零值.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <param name="defaultValue">无法解析时的返回值.</param>
        /// <returns>生效的整数或默认值.</returns>
        public long GetLong(string key, long defaultValue = 0L)
        {
            return long.TryParse(this.GetValue(key).StringValue, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : defaultValue;
        }

        /// <summary>读取浮点配置值, 先按字符串视图解析以保留真实零值.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <param name="defaultValue">无法解析时的返回值.</param>
        /// <returns>生效的浮点值或默认值.</returns>
        public double GetDouble(string key, double defaultValue = 0d)
        {
            if (double.TryParse(this.GetValue(key).StringValue, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) && !double.IsInfinity(parsed) && !double.IsNaN(parsed))
                return parsed;
            return defaultValue;
        }

        /// <summary>读取布尔配置值.</summary>
        /// <param name="key">Remote Config 键名.</param>
        /// <param name="defaultValue">无法解析时的返回值.</param>
        /// <returns>生效的布尔值或默认值.</returns>
        public bool GetBool(string key, bool defaultValue = false)
        {
            return RemoteConfigValue.ParseBoolean(this.GetValue(key).StringValue, defaultValue);
        }
    }
}
