namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>首次安装版本写入用户属性时使用的持久化键和属性名.</summary>
    public sealed class FirstVersionConfig
    {
        /// <summary>保存首次版本的本地键, 留空时停用首次版本写入.</summary>
        public string PlayerPrefsKey { get; set; } = "FirstVersion";

        /// <summary>写入 Firebase Analytics 的用户属性名, 留空时只保存本地键.</summary>
        public string PropertyName { get; set; } = "first_version";

        /// <summary>复制初始化时冻结的首次版本配置.</summary>
        /// <returns>与宿主对象不再共享引用的配置副本.</returns>
        internal FirstVersionConfig Clone()
        {
            return new FirstVersionConfig
            {
                PlayerPrefsKey = this.PlayerPrefsKey,
                PropertyName = this.PropertyName
            };
        }
    }
}
