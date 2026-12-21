using System;
using System.Collections.Generic;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Storage.KeyValue
{
    /// <summary>离线模拟和测试使用的内存键值存储, 不读写设备文件或 PlayerPrefs.</summary>
    public sealed class MemoryKeyValueStore : IAdKeyValueStore
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal); // 本次进程内保存的键值副本.
        private readonly object _gate = new object(); // 保护键值读写, 允许回调线程并发访问.

        /// <summary>读取指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="defaultValue">键不存在时返回的文本.</param>
        /// <returns>已保存的字符串或默认值.</returns>
        public string GetString(string key, string defaultValue = "")
        {
            // 空键属于调用方配置错误, 返回默认值并记录告警, 不中断业务流程.
            if (string.IsNullOrWhiteSpace(key))
            {
                AdsLog.Warn("读取内存键值失败, 键名为空, 返回默认值.");
                return defaultValue;
            }

            lock (this._gate)
            {
                return this._values.TryGetValue(key, out var value) ? value : defaultValue;
            }
        }

        /// <summary>写入指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="value">待保存的文本, 空值按空字符串保存.</param>
        public void SetString(string key, string value)
        {
            // 空键无法回读, 直接记录告警并跳过写入.
            if (string.IsNullOrWhiteSpace(key))
            {
                AdsLog.Warn("写入内存键值失败, 键名为空.");
                return;
            }

            lock (this._gate)
            {
                this._values[key] = value ?? string.Empty;
            }
        }

        /// <summary>删除指定键, 不存在时不产生副作用.</summary>
        /// <param name="key">本地存储键.</param>
        public void DeleteKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (this._gate)
            {
                this._values.Remove(key);
            }
        }

        /// <summary>按键检查原有记录是否存在, 同时兼容旧版本保存的整型标记.</summary>
        /// <param name="key">非空的存储键.</param>
        /// <returns>已写入过该键时返回真.</returns>
        public bool HasKey(string key)
        {
            lock (this._gate)
                return this._values.ContainsKey(key);
        }

        /// <summary>内存测试在写入时立即生效, 无需单独刷新.</summary>
        public void Save()
        {
        }
    }
}
