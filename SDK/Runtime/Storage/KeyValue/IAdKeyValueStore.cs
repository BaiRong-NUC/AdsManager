namespace LSFramework.Ads.Storage.KeyValue
{
    /// <summary>首次版本、业务事件去重和累计值共用的轻量键值存储抽象.</summary>
    public interface IAdKeyValueStore
    {
        /// <summary>读取指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="defaultValue">键不存在或值为空时返回的文本.</param>
        /// <returns>已保存的字符串或默认值.</returns>
        string GetString(string key, string defaultValue = "");

        /// <summary>写入指定键的字符串值.</summary>
        /// <param name="key">本地存储键.</param>
        /// <param name="value">待保存的文本, 空值按空字符串保存.</param>
        void SetString(string key, string value);

        /// <summary>删除指定键, 不存在时不产生副作用.</summary>
        /// <param name="key">本地存储键.</param>
        void DeleteKey(string key);

        /// <summary>按键检查原有记录是否存在, 同时兼容旧版本保存的整型标记.</summary>
        /// <param name="key">非空的存储键.</param>
        /// <returns>已写入过该键时返回真.</returns>
        bool HasKey(string key);

        /// <summary>需要跨启动去重的低频事件提交后, 主动保存当前变更.</summary>
        void Save();
    }
}
