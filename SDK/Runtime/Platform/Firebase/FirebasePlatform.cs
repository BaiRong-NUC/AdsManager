#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Firebase;
using Firebase.Analytics;
using Firebase.Crashlytics;
using Firebase.RemoteConfig;
using UnityEngine;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>封装 Firebase App、Analytics、Remote Config 与 Crashlytics 的 Unity 调用.</summary>
    public sealed class FirebasePlatform : IFirebasePlatform
    {
        /// <summary>当前 Unity 应用版本, 用于首次版本只写一次.</summary>
        public string ApplicationVersion => Application.version;

        /// <summary>发起 Firebase 原生依赖检查并映射为 SDK 内部状态.</summary>
        /// <returns>依赖检查完成后返回的可用状态.</returns>
        public async Task<FirebaseDependencyStatus> CheckAndFixDependenciesAsync()
        {
            // 原生依赖检查可能等待 Android 或 iOS 初始化, 结果由调用方异步等待, 不阻塞其他帧步骤.
            var status = await FirebaseApp.CheckAndFixDependenciesAsync();
            return status switch
            {
                DependencyStatus.Available => FirebaseDependencyStatus.Available,
                DependencyStatus.UnavailableInvalid => FirebaseDependencyStatus.Invalid,
                DependencyStatus.UnavailableDisabled
                    or DependencyStatus.UnavilableMissing
                    or DependencyStatus.UnavailablePermission
                    or DependencyStatus.UnavailableUpdaterequired
                    or DependencyStatus.UnavailableUpdating
                    or DependencyStatus.UnavailableOther => FirebaseDependencyStatus.Unavailable,
                _ => FirebaseDependencyStatus.Unknown
            };
        }

        /// <summary>设置 Crashlytics 是否把未捕获异常按致命错误上报.</summary>
        /// <param name="enabled">是否按致命错误上报.</param>
        public void SetCrashlyticsUncaughtExceptionsAsFatal(bool enabled)
        {
            Crashlytics.ReportUncaughtExceptionsAsFatal = enabled;
        }

        /// <summary>写入一个 Firebase Analytics 用户属性.</summary>
        /// <param name="name">用户属性名.</param>
        /// <param name="value">用户属性值, 空字符串用于清空.</param>
        public void SetUserProperty(string name, string value)
        {
            FirebaseAnalytics.SetUserProperty(name, value);
        }

        /// <summary>把 SDK 的只读默认值集合复制为 Firebase 接受的可变字典后写入.</summary>
        /// <param name="defaults">配置键和默认值的只读副本.</param>
        /// <returns>默认值写入完成的任务.</returns>
        public Task SetRemoteConfigDefaultsAsync(IReadOnlyDictionary<string, object> defaults)
        {
            // Firebase 接口接收 Dictionary, 这里复制一份避免异步执行期间读取宿主可变集合.
            var copy = new Dictionary<string, object>(StringComparer.Ordinal);
            if (defaults != null)
            {
                foreach (var pair in defaults)
                    copy[pair.Key] = pair.Value;
            }

            return FirebaseRemoteConfig.DefaultInstance.SetDefaultsAsync(copy);
        }

        /// <summary>按允许的缓存时长拉取 Remote Config.</summary>
        /// <param name="cacheExpiration">允许使用缓存的最长时间.</param>
        /// <returns>拉取完成的任务, 失败时任务异常结束.</returns>
        public async Task FetchRemoteConfigAsync(TimeSpan cacheExpiration)
        {
            // 平台任务完成时仍需检查实际拉取状态, 防止限流或无网络时沿用上次激活的实验组.
            var remote = FirebaseRemoteConfig.DefaultInstance;
            await remote.FetchAsync(cacheExpiration);
            var info = remote.Info;
            if (info.LastFetchStatus != LastFetchStatus.Success)
                throw new InvalidOperationException($"Remote Config 拉取失败, status={info.LastFetchStatus}, reason={info.LastFetchFailureReason}.");
        }

        /// <summary>激活最近一次成功拉取的 Remote Config.</summary>
        /// <returns>激活完成的任务.</returns>
        public Task ActivateRemoteConfigAsync()
        {
            return FirebaseRemoteConfig.DefaultInstance.ActivateAsync();
        }

        /// <summary>读取已激活 Remote Config 键并转换为统一的四种标量视图.</summary>
        /// <param name="key">配置键名.</param>
        /// <returns>包含字符串、整数、浮点和布尔视图的配置值.</returns>
        public RemoteConfigValue GetRemoteConfigValue(string key)
        {
            // Firebase 的字符串视图同时保留原始文本, 统一按固定格式解析其他标量, 避免区域设置差异.
            var value = FirebaseRemoteConfig.DefaultInstance.GetValue(key);
            // StaticValue 表示远端和默认表都没有该键, 不能将其解释成明确的 0 或 false.
            return value.Source == ValueSource.StaticValue
                ? default
                : RemoteConfigValue.FromDefault(value.StringValue ?? string.Empty);
        }
    }
}
#endif
