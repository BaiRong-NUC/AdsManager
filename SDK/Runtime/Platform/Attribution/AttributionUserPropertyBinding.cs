using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Platform.Attribution
{
    /// <summary>把厂商无关归因字段映射到 Firebase 用户属性.</summary>
    public sealed class AttributionUserPropertyBinding
    {
        /// <summary>写入的 Firebase 用户属性名.</summary>
        public string PropertyName { get; set; }

        /// <summary>读取的归因字段.</summary>
        public AttributionField Field { get; set; }

        /// <summary>尚未收到归因或字段为空时写入的默认值, 空字符串用于明确清空属性.</summary>
        public string DefaultValue { get; set; } = "null";

        /// <summary>把归因回调值转换为用户属性值.</summary>
        /// <param name="attribution">当前有效归因, 尚未收到时为空.</param>
        /// <returns>最终写入 Firebase 的属性值.</returns>
        internal string Resolve(AttributionInfo attribution)
        {
            // 归因尚未到达时写入确定的初始值, 避免缺失属性与空字符串混淆.
            if (attribution == null)
                return this.DefaultValue;

            // 回调缺少当前字段时继续使用默认值, 保持旧 SDK 的 null 占位口径.
            var value = attribution.GetField(this.Field);
            return string.IsNullOrEmpty(value) ? this.DefaultValue : value;
        }

        /// <summary>复制初始化时冻结的归因属性映射.</summary>
        /// <returns>与宿主对象不再共享引用的映射副本.</returns>
        internal AttributionUserPropertyBinding Clone()
        {
            return new AttributionUserPropertyBinding
            {
                PropertyName = this.PropertyName,
                Field = this.Field,
                DefaultValue = this.DefaultValue
            };
        }
    }
}
