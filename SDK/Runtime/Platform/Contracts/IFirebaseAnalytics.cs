using System.Collections.Generic;

namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>仅允许采集层输出已通过检查的事件与属性, 平台初始化由生命周期独立负责.</summary>
    public interface IFirebaseAnalytics
    {
        /// <summary>向当前平台提交一条事件.</summary>
        /// <param name="name">事件名称.</param>
        /// <param name="parameters">保留原始类型的参数表, 允许为空.</param>
        void LogEvent(string name, IReadOnlyDictionary<string, object> parameters);

        /// <summary>写入一个 Analytics 用户属性.</summary>
        /// <param name="name">用户属性名.</param>
        /// <param name="value">用户属性值, 空字符串用于清空.</param>
        void SetUserProperty(string name, string value);
    }
}
