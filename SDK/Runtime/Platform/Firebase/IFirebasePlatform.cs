using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>Firebase 依赖检查返回的可用状态.</summary>
    public enum FirebaseDependencyStatus
    {
        Available,
        Unavailable,
        Invalid,
        Unknown
    }

    /// <summary>Firebase 平台适配器封装 App、Analytics、Remote Config 与 Crashlytics 的底层调用.</summary>
    public interface IFirebasePlatform
    {
        /// <summary>当前应用版本字符串, 用于首次版本只写一次.</summary>
        string ApplicationVersion { get; }

        /// <summary>发起并等待 Firebase 原生依赖修复.</summary>
        /// <returns>依赖检查结果.</returns>
        Task<FirebaseDependencyStatus> CheckAndFixDependenciesAsync();

        /// <summary>设置未捕获异常是否按致命错误上报.</summary>
        /// <param name="enabled">是否按致命错误上报.</param>
        void SetCrashlyticsUncaughtExceptionsAsFatal(bool enabled);

        /// <summary>写入一个 Analytics 用户属性.</summary>
        /// <param name="name">用户属性名.</param>
        /// <param name="value">用户属性值, 空字符串用于清空.</param>
        void SetUserProperty(string name, string value);

        /// <summary>设置 Remote Config 默认值.</summary>
        /// <param name="defaults">配置键和默认值的副本.</param>
        /// <returns>默认值写入完成的任务.</returns>
        Task SetRemoteConfigDefaultsAsync(IReadOnlyDictionary<string, object> defaults);

        /// <summary>按缓存时长拉取 Remote Config.</summary>
        /// <param name="cacheExpiration">允许使用缓存的最长时间.</param>
        /// <returns>拉取完成的任务, 失败时任务异常结束.</returns>
        Task FetchRemoteConfigAsync(TimeSpan cacheExpiration);

        /// <summary>激活最近一次成功拉取的 Remote Config.</summary>
        /// <returns>激活完成的任务.</returns>
        Task ActivateRemoteConfigAsync();

        /// <summary>读取当前已激活 Remote Config 的指定键.</summary>
        /// <param name="key">配置键名.</param>
        /// <returns>包含字符串、整数、浮点和布尔视图的配置值.</returns>
        RemoteConfigValue GetRemoteConfigValue(string key);
    }
}
