#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Storage.KeyValue
{
    /// <summary>Unity 默认键值存储, 沿用旧 SDK 的 PlayerPrefs 键名和取值语义.</summary>
    public sealed class PlayerPrefsKeyValueStore : IAdKeyValueStore
    {
        /// <summary>读取指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="defaultValue">键不存在时返回的文本.</param>
        /// <returns>PlayerPrefs 中保存的字符串或默认值.</returns>
        public string GetString(string key, string defaultValue = "")
        {
            // 空键无法对应 PlayerPrefs 键, 记录告警并返回默认值.
            if (string.IsNullOrWhiteSpace(key))
            {
                AdsLog.Warn("读取 PlayerPrefs 失败, 键名为空, 返回默认值.");
                return defaultValue;
            }

            return UnityEngine.PlayerPrefs.GetString(key, defaultValue ?? string.Empty);
        }

        /// <summary>写入指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="value">待保存的文本, 空值按空字符串保存.</param>
        public void SetString(string key, string value)
        {
            // 空键无法持久化, 记录告警后跳过.
            if (string.IsNullOrWhiteSpace(key))
            {
                AdsLog.Warn("写入 PlayerPrefs 失败, 键名为空.");
                return;
            }

            UnityEngine.PlayerPrefs.SetString(key, value ?? string.Empty);
        }

        /// <summary>删除指定键, 不存在时不产生副作用.</summary>
        /// <param name="key">本地存储键.</param>
        public void DeleteKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            UnityEngine.PlayerPrefs.DeleteKey(key);
        }

        /// <summary>按键检查原有记录是否存在, 同时兼容旧版本保存的整型标记.</summary>
        /// <param name="key">非空的存储键.</param>
        /// <returns>已写入过该键时返回真.</returns>
        public bool HasKey(string key) => UnityEngine.PlayerPrefs.HasKey(key);

        /// <summary>立即将唯一事件标记保存到本地.</summary>
        public void Save() => UnityEngine.PlayerPrefs.Save();
    }
}
#endif
