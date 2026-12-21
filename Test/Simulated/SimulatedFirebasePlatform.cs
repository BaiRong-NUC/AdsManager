using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LSFramework.Ads.Platform.Firebase;

namespace LSFramework.Ads.Test.Simulated
{
    /// <summary>可逐项断言时序与结果的 Firebase 假平台, 不发送任何远程请求.</summary>
    internal sealed class SimulatedFirebasePlatform : IFirebasePlatform
    {
        private readonly TaskCompletionSource<FirebaseDependencyStatus> _dependency =
            new TaskCompletionSource<FirebaseDependencyStatus>(); // 用例手工控制的依赖检查结果.
        private readonly TaskCompletionSource<bool> _defaultsGate =
            new TaskCompletionSource<bool>(); // 用例手工释放的 Remote Config 默认值任务.
        private readonly TaskCompletionSource<bool> _fetchGate =
            new TaskCompletionSource<bool>(); // 用例手工释放的 Remote Config 拉取任务.
        private readonly TaskCompletionSource<bool> _activateGate =
            new TaskCompletionSource<bool>(); // 用例手工释放的 Remote Config 激活任务.
        private readonly Dictionary<string, object> _defaults = new Dictionary<string, object>(StringComparer.Ordinal); // SDK 写入的默认值.
        private readonly Dictionary<string, object> _remote = new Dictionary<string, object>(StringComparer.Ordinal); // 用例注入的远程值.

        /// <summary>当前应用版本.</summary>
        public string ApplicationVersion { get; set; } = "1.0.0";

        /// <summary>Crashlytics 是否按致命错误上报.</summary>
        internal bool CrashlyticsFatalEnabled { get; private set; }

        /// <summary>累计设置 Crashlytics 致命异常开关的次数.</summary>
        internal int CrashlyticsSetCalls { get; private set; }

        /// <summary>累计依赖检查调用次数.</summary>
        internal int DependencyCheckCalls { get; private set; }

        /// <summary>模拟依赖检查同步抛出异常.</summary>
        internal bool ThrowOnDependencyCheck { get; set; }

        /// <summary>模拟依赖检查未返回任务.</summary>
        internal bool ReturnNullDependencyTask { get; set; }

        /// <summary>累计设置默认值调用次数.</summary>
        internal int SetDefaultsCalls { get; private set; }

        /// <summary>累计拉取调用次数.</summary>
        internal int FetchCalls { get; private set; }

        /// <summary>累计激活调用次数.</summary>
        internal int ActivateCalls { get; private set; }

        /// <summary>默认值写入失败时, 用于核对离线快照与真实零值的区别.</summary>
        internal bool FailDefaults { get; set; }

        /// <summary>指定一个在读取时抛错的键, 其他键仍可正常读取.</summary>
        internal string InvalidKey { get; set; }

        /// <summary>模拟远程拉取失败.</summary>
        internal bool FailFetch { get; set; }

        /// <summary>模拟默认值任务保持挂起, 等待用例手工释放.</summary>
        internal bool BlockSetDefaults { get; set; }

        /// <summary>模拟拉取任务保持挂起, 等待用例手工释放.</summary>
        internal bool BlockFetch { get; set; }

        /// <summary>模拟激活任务保持挂起, 等待用例手工释放.</summary>
        internal bool BlockActivate { get; set; }

        /// <summary>最近一次拉取使用的缓存时长.</summary>
        internal TimeSpan LastCacheExpiration { get; private set; }

        /// <summary>最近一次 SDK 传入的默认值副本.</summary>
        internal IReadOnlyDictionary<string, object> LastDefaults { get; private set; }

        /// <summary>按投递顺序保存的本地事件快照.</summary>
        internal List<(string Name, IReadOnlyDictionary<string, object> Parameters)> Events { get; } =
            new List<(string Name, IReadOnlyDictionary<string, object> Parameters)>();

        /// <summary>记录一次本地投递并复制参数, 避免接收后修改原字典污染断言.</summary>
        /// <param name="name">本次事件名.</param>
        /// <param name="parameters">待复制的参数表.</param>
        public void LogEvent(string name, IReadOnlyDictionary<string, object> parameters)
        {
            var snapshot = parameters == null ? null : new Dictionary<string, object>(parameters);
            this.Events.Add((name, snapshot));
        }

        /// <summary>记录写入的用户属性顺序.</summary>
        internal List<(string Name, string Value)> PropertyWrites { get; } = new List<(string Name, string Value)>();

        /// <summary>按属性名保存最近一次写入值.</summary>
        internal Dictionary<string, string> UserProperties { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>公开入口默认同步就绪, 初始化时序用例可手动控制依赖结果.</summary>
        /// <param name="available">是否在构造后立即完成依赖检查.</param>
        internal SimulatedFirebasePlatform(bool available = true)
        {
            if (available)
                this.SetDependencyResult(FirebaseDependencyStatus.Available);
        }

        /// <summary>提前完成依赖检查, 返回指定状态.</summary>
        /// <param name="status">依赖检查状态.</param>
        internal void SetDependencyResult(FirebaseDependencyStatus status)
        {
            this._dependency.TrySetResult(status);
        }

        /// <summary>模拟依赖检查任务抛出异常.</summary>
        /// <param name="exception">要注入给调用方的异常.</param>
        internal void FailDependency(Exception exception)
        {
            this._dependency.TrySetException(exception);
        }

        /// <summary>释放被阻塞的默认值写入任务.</summary>
        internal void ReleaseDefaults()
        {
            this._defaultsGate.TrySetResult(true);
        }

        /// <summary>释放被阻塞的 Remote Config 拉取任务.</summary>
        internal void ReleaseFetch()
        {
            this._fetchGate.TrySetResult(true);
        }

        /// <summary>释放被阻塞的 Remote Config 激活任务.</summary>
        internal void ReleaseActivate()
        {
            this._activateGate.TrySetResult(true);
        }

        /// <summary>注入一个模拟远程配置值.</summary>
        /// <param name="key">配置键名.</param>
        /// <param name="value">模拟远程值.</param>
        internal void SetRemoteValue(string key, object value)
        {
            this._remote[key] = value;
        }

        /// <summary>返回可手工完成的依赖检查任务.</summary>
        /// <returns>依赖检查结果任务.</returns>
        public Task<FirebaseDependencyStatus> CheckAndFixDependenciesAsync()
        {
            this.DependencyCheckCalls++;
            if (this.ThrowOnDependencyCheck)
                throw new InvalidOperationException("模拟依赖检查发起失败.");
            if (this.ReturnNullDependencyTask)
                return null;
            return this._dependency.Task;
        }

        /// <summary>记录 Crashlytics 配置.</summary>
        /// <param name="enabled">是否按致命错误上报.</param>
        public void SetCrashlyticsUncaughtExceptionsAsFatal(bool enabled)
        {
            this.CrashlyticsSetCalls++;
            this.CrashlyticsFatalEnabled = enabled;
        }

        /// <summary>记录用户属性写入.</summary>
        /// <param name="name">属性名.</param>
        /// <param name="value">属性值.</param>
        public void SetUserProperty(string name, string value)
        {
            this.PropertyWrites.Add((name, value));
            this.UserProperties[name] = value;
        }

        /// <summary>记录 SDK 写入的默认值并同步完成.</summary>
        /// <param name="defaults">默认值集合.</param>
        /// <returns>已完成的任务.</returns>
        public Task SetRemoteConfigDefaultsAsync(IReadOnlyDictionary<string, object> defaults)
        {
            this.SetDefaultsCalls++;
            if (this.FailDefaults)
                return Task.FromException(new InvalidOperationException("模拟默认值设置失败."));

            // 仅保存成功写入的值, 避免在平台失败时掩盖 SDK 回退问题.
            var copy = new Dictionary<string, object>(StringComparer.Ordinal);
            if (defaults != null)
            {
                foreach (var pair in defaults)
                {
                    this._defaults[pair.Key] = pair.Value;
                    copy[pair.Key] = pair.Value;
                }
            }
            this.LastDefaults = copy;
            if (this.BlockSetDefaults)
                return this._defaultsGate.Task;
            return Task.CompletedTask;
        }

        /// <summary>模拟 Remote Config 拉取, 可配置为失败.</summary>
        /// <param name="cacheExpiration">允许的缓存时长.</param>
        /// <returns>完成或失败的任务.</returns>
        public Task FetchRemoteConfigAsync(TimeSpan cacheExpiration)
        {
            this.FetchCalls++;
            this.LastCacheExpiration = cacheExpiration;
            if (this.BlockFetch)
                return this._fetchGate.Task;
            return this.FailFetch
                ? Task.FromException(new InvalidOperationException("模拟拉取失败."))
                : Task.CompletedTask;
        }

        /// <summary>记录一次远程配置激活.</summary>
        /// <returns>已完成的任务.</returns>
        public Task ActivateRemoteConfigAsync()
        {
            this.ActivateCalls++;
            if (this.BlockActivate)
                return this._activateGate.Task;
            return Task.CompletedTask;
        }

        /// <summary>读取远程值或回退到 SDK 默认值.</summary>
        /// <param name="key">配置键名.</param>
        /// <returns>统一标量视图.</returns>
        public RemoteConfigValue GetRemoteConfigValue(string key)
        {
            if (key == this.InvalidKey)
                throw new InvalidOperationException("模拟字段读取失败.");
            if (this._remote.TryGetValue(key, out var remote))
                return RemoteConfigValue.FromDefault(remote);
            return this._defaults.TryGetValue(key, out var fallback)
                ? RemoteConfigValue.FromDefault(fallback)
                : default;
        }
    }
}
