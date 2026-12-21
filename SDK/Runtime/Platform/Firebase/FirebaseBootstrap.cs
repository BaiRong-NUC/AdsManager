using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>按旧 SDK 顺序执行 Firebase 依赖检查、Crashlytics、首次版本、初始属性和 Remote Config.</summary>
    public sealed class FirebaseBootstrap : IDisposable
    {
        private readonly IFirebasePlatform _platform; // Firebase 底层调用出口, 可注入假实现.
        private readonly IAdKeyValueStore _store; // 首次版本持久化使用的本地键值存储.
        private readonly FirebaseConfig _config; // 初始化开始时冻结的 Firebase 配置.
        private readonly IScheduler _timeoutScheduler; // 提供依赖检查和 Remote Config 超时的调度器, 可为空.
        private IDisposable _dependencyTimeout; // 等待依赖检查结果的超时任务.
        private IDisposable _remoteConfigTimeout; // 等待 Remote Config 拉取激活的超时任务.
        private bool _started; // 防止重复发起依赖检查.
        private bool _disposed; // 释放后不再启动或完成任何异步步骤.
        private bool _timedOut; // 依赖检查是否已按超时报告失败, 供迟到成功日志区分.
        private bool _remoteConfigStarted; // Remote Config 流程是否已经启动.
        private bool _remoteConfigCompleted; // 是否已应用远程值或默认值, 保证只通知业务一次.

        /// <summary>Firebase App 依赖检查成功后为 true, 不等待 Remote Config.</summary>
        public bool IsReady { get; private set; }

        /// <summary>Firebase 依赖检查失败或超时的原因, 成功时为空.</summary>
        public string Error { get; private set; }

        /// <summary>Remote Config 已应用远程值或回退默认值后为 true.</summary>
        public bool RemoteConfigApplied { get; private set; }

        /// <summary>Remote Config 降级到默认值的原因, 成功时为空.</summary>
        public string RemoteConfigError { get; private set; }

        /// <summary>Firebase 就绪状态或 Remote Config 状态变化时触发.</summary>
        public event Action Changed;

        /// <summary>绑定底层平台、键值存储与已校验的配置.</summary>
        /// <param name="platform">Firebase App、Analytics、Remote Config 和 Crashlytics 出口.</param>
        /// <param name="store">保存首次版本等本地键值的存储.</param>
        /// <param name="config">初始化时冻结的 Firebase 配置.</param>
        /// <param name="timeoutScheduler">可选超时调度器, 为空时只依赖平台任务自身完成.</param>
        public FirebaseBootstrap(
            IFirebasePlatform platform,
            IAdKeyValueStore store,
            FirebaseConfig config,
            IScheduler timeoutScheduler = null)
        {
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
            this._store = store ?? throw new ArgumentNullException(nameof(store));
            this._config = config ?? throw new ArgumentNullException(nameof(config));
            this._timeoutScheduler = timeoutScheduler;
        }

        /// <summary>注册超时并调用一次 Firebase 依赖检查, 结果异步返回且不阻塞后续帧.</summary>
        public void Start()
        {
            // 重复初始化或退出后不再发起第二次检查.
            if (this._disposed || this._started)
                return;
            this._started = true;

            // 先登记超时, 再发起依赖检查, 避免任务同步完成时留下无主定时器.
            this.ScheduleDependencyTimeout();

            Task<FirebaseDependencyStatus> task;
            try
            {
                task = this._platform.CheckAndFixDependenciesAsync();
            }
            catch (Exception exception)
            {
                this.FailDependency($"Firebase 依赖检查发起失败. {exception}", exception);
                return;
            }

            if (task == null)
            {
                this.FailDependency("Firebase 依赖检查未返回任务.", null);
                return;
            }

            // 等待依赖检查期间不触发任何其他平台步骤, 其余帧步骤由运行时自行调度.
            _ = this.CompleteDependencyAsync(task);
        }

        /// <summary>以主线程继续处理依赖检查结果, 同步完成的任务会在当前调用内继续执行.</summary>
        /// <param name="task">平台返回的依赖检查任务.</param>
        /// <returns>依赖结果处理完成时结束的任务.</returns>
        private async Task CompleteDependencyAsync(Task<FirebaseDependencyStatus> task)
        {
            FirebaseDependencyStatus status;
            try
            {
                status = await task;
            }
            catch (Exception exception)
            {
                if (!this._disposed)
                    this.FailDependency($"Firebase 依赖检查异常. {exception}", exception);
                return;
            }

            if (this._disposed)
                return;

            this.HandleDependencyStatus(status);
        }

        /// <summary>登记依赖检查超时, 超时只更新状态并等待可能的迟到成功.</summary>
        private void ScheduleDependencyTimeout()
        {
            if (this._timeoutScheduler == null || this._config.DependencyTimeout <= TimeSpan.Zero)
                return;

            try
            {
                this._dependencyTimeout = this._timeoutScheduler.Schedule(this._config.DependencyTimeout, this.OnDependencyTimeout);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 依赖检查超时登记失败, 继续等待平台结果. {exception}");
            }
        }

        /// <summary>依赖检查长时间未返回时记录超时错误, 迟到成功仍可继续配置.</summary>
        private void OnDependencyTimeout()
        {
            if (this._disposed || this.IsReady || this._timedOut)
                return;

            this._timedOut = true;
            var message = $"Firebase 依赖检查超时, timeout={this._config.DependencyTimeout}.";
            AdsLog.Warn(message);
            this.Error = message;
            this.NotifyChanged();
        }

        /// <summary>处理依赖检查最终结果, 可用时完成基础配置并异步启动 Remote Config.</summary>
        /// <param name="status">Firebase 平台返回的依赖状态.</param>
        private void HandleDependencyStatus(FirebaseDependencyStatus status)
        {
            this.DisposeDependencyTimeout();
            if (this._disposed || this.IsReady)
                return;

            // 非可用状态只记录失败原因, 不改动 Adjust 与 MAX 的固定帧步骤.
            if (status != FirebaseDependencyStatus.Available)
            {
                var message = $"Firebase 依赖检查失败, status={status}.";
                AdsLog.Error(message);
                this.Error = message;
                this.NotifyChanged();
                return;
            }

            // 依赖可用后立即开放 Firebase 采集, 再同步执行本地基础配置.
            this.IsReady = true;
            this.Error = null;
            if (this._timedOut)
                AdsLog.Info("Firebase 依赖检查迟到成功, 更新就绪状态并继续基础配置.");
            this._timedOut = false;

            this.ApplyCrashlytics();
            this.ApplyFirstVersion();
            this.ApplyInitialUserProperties();
            this.NotifyChanged();

            // Remote Config 有独立状态, 不阻塞 FirebaseReady 的发布.
            this.StartRemoteConfig();
        }

        /// <summary>按配置设置 Crashlytics, 异常只记录告警不影响 Firebase 就绪.</summary>
        private void ApplyCrashlytics()
        {
            try
            {
                this._platform.SetCrashlyticsUncaughtExceptionsAsFatal(
                    this._config.Crashlytics?.ReportUncaughtExceptionsAsFatal ?? true);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Crashlytics 配置失败, 继续 Firebase 初始化. {exception}");
            }
        }

        /// <summary>首次版本为空时写入本地键并同步用户属性, 已存在时不重复写入.</summary>
        private void ApplyFirstVersion()
        {
            var firstVersion = this._config.FirstVersion;
            if (firstVersion == null || string.IsNullOrWhiteSpace(firstVersion.PlayerPrefsKey))
                return;

            try
            {
                // 旧 SDK 以键为空作为首次写入条件, 已存在时保留原版本号.
                if (!string.IsNullOrEmpty(this._store.GetString(firstVersion.PlayerPrefsKey, string.Empty)))
                    return;

                var version = this._platform.ApplicationVersion ?? string.Empty;
                if (string.IsNullOrEmpty(version))
                {
                    AdsLog.Warn("应用版本为空, 跳过首次版本写入.");
                    return;
                }

                this._store.SetString(firstVersion.PlayerPrefsKey, version);
                if (!string.IsNullOrWhiteSpace(firstVersion.PropertyName))
                    this.SetUserProperty(firstVersion.PropertyName, version);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"首次版本写入失败, 继续 Firebase 初始化. {exception}");
            }
        }

        /// <summary>读取并写入宿主提供的初始用户属性, 宿主回调异常不打断初始化.</summary>
        private void ApplyInitialUserProperties()
        {
            var provider = this._config.InitialUserProperties;
            if (provider == null)
                return;

            IReadOnlyDictionary<string, string> properties;
            try
            {
                properties = provider();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取 Firebase 初始用户属性失败, 继续初始化. {exception}");
                return;
            }

            if (properties == null)
                return;

            foreach (var pair in properties)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                    this.SetUserProperty(pair.Key, pair.Value ?? string.Empty);
            }
        }

        /// <summary>写入一个 Firebase 用户属性, 未就绪时丢弃并记录告警.</summary>
        /// <param name="name">用户属性名.</param>
        /// <param name="value">用户属性值, 空字符串用于清除属性.</param>
        /// <returns>本次已调用底层平台时为 true.</returns>
        public bool SetUserProperty(string name, string value)
        {
            // 未就绪时不缓存属性写入, 由后续流程按当前状态重新同步.
            if (this._disposed || !this.IsReady || string.IsNullOrWhiteSpace(name))
                return false;

            try
            {
                this._platform.SetUserProperty(name, value ?? string.Empty);
                return true;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 用户属性写入失败, name={name}. {exception}");
                return false;
            }
        }

        /// <summary>启动 Remote Config 默认值、拉取、激活和一次性应用.</summary>
        private void StartRemoteConfig()
        {
            if (this._disposed || this._remoteConfigStarted)
                return;
            this._remoteConfigStarted = true;

            var remoteConfig = this._config.RemoteConfig ?? new RemoteConfigConfig();
            if (this._timeoutScheduler != null && remoteConfig.FetchTimeout > TimeSpan.Zero)
            {
                try
                {
                    this._remoteConfigTimeout = this._timeoutScheduler.Schedule(remoteConfig.FetchTimeout, this.OnRemoteConfigTimeout);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"Remote Config 超时登记失败, 继续等待拉取结果. {exception}");
                }
            }

            _ = this.RunRemoteConfigAsync(remoteConfig);
        }

        /// <summary>串行设置默认值、拉取并激活, 失败时回退到配置默认值.</summary>
        /// <param name="remoteConfig">本次运行冻结的 Remote Config 配置.</param>
        /// <returns>流程结束时完成的任务.</returns>
        private async Task RunRemoteConfigAsync(RemoteConfigConfig remoteConfig)
        {
            var defaults = CopyDefaults(remoteConfig.Defaults);

            // 默认值、拉取和激活共用一次总超时. 任一阶段失败都从冻结副本恢复, 避免把缺键读成真实零值.
            try
            {
                await this._platform.SetRemoteConfigDefaultsAsync(defaults);
                if (this._disposed || this._remoteConfigCompleted)
                    return;

                // 默认值注册成功后才请求服务, 防止远端未覆盖的部分丢失本地配置.
                var cacheExpiration = TimeSpan.FromHours(Math.Max(0, remoteConfig.CacheHours));
                await this._platform.FetchRemoteConfigAsync(cacheExpiration);
                if (this._disposed || this._remoteConfigCompleted)
                    return;
                await this._platform.ActivateRemoteConfigAsync();
            }
            catch (Exception exception)
            {
                if (this._disposed || this._remoteConfigCompleted)
                    return;
                AdsLog.Warn($"Remote Config 设置默认值、拉取或激活失败, 使用本次冻结的默认值. {exception}");
                this.ApplyRemoteConfig(remoteConfig, true, exception.Message);
                return;
            }

            if (this._disposed || this._remoteConfigCompleted)
                return;

            this.ApplyRemoteConfig(remoteConfig, false, null);
        }

        /// <summary>Remote Config 超过等待上限时应用默认值并结束本次业务通知.</summary>
        private void OnRemoteConfigTimeout()
        {
            if (this._disposed || this._remoteConfigCompleted)
                return;

            var remoteConfig = this._config.RemoteConfig ?? new RemoteConfigConfig();
            var message = $"Remote Config 拉取超时, timeout={remoteConfig.FetchTimeout}.";
            AdsLog.Warn(message);
            this.ApplyRemoteConfig(remoteConfig, true, message);
        }

        /// <summary>构造不可变快照, 同步字段属性并只调用一次业务回调.</summary>
        /// <param name="remoteConfig">本次运行冻结的 Remote Config 配置.</param>
        /// <param name="isFallback">是否因失败或无网络回退默认值.</param>
        /// <param name="failureReason">回退原因, 成功时为空.</param>
        private void ApplyRemoteConfig(RemoteConfigConfig remoteConfig, bool isFallback, string failureReason)
        {
            // 超时、失败和正常完成可能交错到达, 先到者负责本次业务通知.
            if (this._disposed || this._remoteConfigCompleted)
                return;
            this._remoteConfigCompleted = true;
            this.DisposeRemoteConfigTimeout();

            var defaults = CopyDefaults(remoteConfig.Defaults);
            var keys = CollectKeys(defaults, remoteConfig.Fields);
            var values = new Dictionary<string, RemoteConfigValue>(StringComparer.Ordinal);

            // 回退时仅读取本地副本. 单键读取失败时保留其他键的有效远程值, 单独记录降级原因.
            foreach (var key in keys)
            {
                if (!isFallback)
                {
                    try
                    {
                        var value = this._platform.GetRemoteConfigValue(key);
                        if (value.HasValue)
                        {
                            values[key] = value;
                            continue;
                        }
                    }
                    catch (Exception exception)
                    {
                        failureReason ??= $"Remote Config 读取失败, key={key}.";
                        AdsLog.Warn($"读取 Remote Config 键失败, 使用默认值, key={key}. {exception}");
                    }
                }

                // 仅在宿主确实提供默认值时放入快照. 缺少值的键保留缺失语义.
                if (defaults.TryGetValue(key, out var fallback) && fallback != null)
                    values[key] = RemoteConfigValue.FromDefault(fallback);
            }

            var snapshot = new RemoteConfigSnapshot(values, isFallback || failureReason != null, failureReason);
            this.SyncRemoteConfigProperties(remoteConfig, snapshot);
            if (this._disposed)
                return;

            // 先更新公开状态, 业务回调读取状态时能看到本次应用结果.
            this.RemoteConfigApplied = true;
            this.RemoteConfigError = snapshot.IsFallback ? failureReason ?? "Remote Config 回退默认值." : null;
            this.NotifyChanged();

            // 宿主可能在状态通知内同步结束本次运行. 退出后禁止继续触发业务回调.
            if (this._disposed)
                return;

            try
            {
                remoteConfig.OnApplied?.Invoke(snapshot);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Remote Config OnApplied 业务回调异常. {exception}");
            }
        }

        /// <summary>按字段映射把生效配置写入 Firebase 用户属性.</summary>
        /// <param name="remoteConfig">包含字段映射的冻结配置.</param>
        /// <param name="snapshot">本次已经构造完成的配置快照.</param>
        private void SyncRemoteConfigProperties(RemoteConfigConfig remoteConfig, RemoteConfigSnapshot snapshot)
        {
            if (remoteConfig.Fields == null)
                return;

            foreach (var field in remoteConfig.Fields)
            {
                if (this._disposed)
                    return;
                if (field == null || string.IsNullOrWhiteSpace(field.Key))
                {
                    AdsLog.Warn("Remote Config 字段映射缺少键名, 已跳过.");
                    continue;
                }

                if (!snapshot.ContainsKey(field.Key))
                    continue;
                string value;
                try
                {
                    value = field.Normalize != null
                        ? field.Normalize(snapshot.GetValue(field.Key))
                        : snapshot.GetValue(field.Key).StringValue;
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"Remote Config 字段归一化异常, key={field.Key}. {exception}");
                    continue;
                }

                // 归一化返回空值时按约定不写入用户属性.
                if (value == null)
                    continue;

                var propertyName = string.IsNullOrWhiteSpace(field.PropertyName) ? field.Key : field.PropertyName;
                this.SetUserProperty(propertyName, value);
            }
        }

        /// <summary>复制默认值字典, 避免异步流程中读取宿主可变集合.</summary>
        /// <param name="source">宿主配置的默认值集合.</param>
        /// <returns>字符串键比较的独立字典副本.</returns>
        private static Dictionary<string, object> CopyDefaults(IReadOnlyDictionary<string, object> source)
        {
            var copy = new Dictionary<string, object>(StringComparer.Ordinal);
            if (source == null)
                return copy;

            foreach (var pair in source)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                    copy[pair.Key] = pair.Value;
            }
            return copy;
        }

        /// <summary>收集默认值键与字段映射键, 决定快照需要保存的配置集合.</summary>
        /// <param name="defaults">本次使用的默认值字典.</param>
        /// <param name="fields">字段属性映射列表.</param>
        /// <returns>去重后的配置键列表.</returns>
        private static List<string> CollectKeys(
            IReadOnlyDictionary<string, object> defaults, IReadOnlyList<RemoteConfigField> fields)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var keys = new List<string>();
            foreach (var key in defaults.Keys)
            {
                if (seen.Add(key))
                    keys.Add(key);
            }

            if (fields != null)
            {
                foreach (var field in fields)
                {
                    if (field != null && !string.IsNullOrWhiteSpace(field.Key) && seen.Add(field.Key))
                        keys.Add(field.Key);
                }
            }
            return keys;
        }

        /// <summary>记录依赖检查发起阶段失败并释放超时任务.</summary>
        /// <param name="message">对外公开的失败原因.</param>
        /// <param name="exception">底层异常, 仅用于日志详情, 可为空.</param>
        private void FailDependency(string message, Exception exception)
        {
            this.DisposeDependencyTimeout();
            if (this._disposed)
                return;

            AdsLog.Error(exception == null ? message : $"{message} {exception}");
            this.Error = message;
            this.NotifyChanged();
        }

        /// <summary>创建配置状态变化通知, 订阅方异常不打断初始化流程.</summary>
        private void NotifyChanged()
        {
            try
            {
                this.Changed?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 状态通知异常, 继续初始化. {exception}");
            }
        }

        /// <summary>释放依赖检查超时任务句柄.</summary>
        private void DisposeDependencyTimeout()
        {
            var timeout = this._dependencyTimeout;
            this._dependencyTimeout = null;
            if (timeout == null)
                return;

            try
            {
                timeout.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"释放 Firebase 依赖超时任务异常. {exception}");
            }
        }

        /// <summary>释放 Remote Config 超时任务句柄.</summary>
        private void DisposeRemoteConfigTimeout()
        {
            var timeout = this._remoteConfigTimeout;
            this._remoteConfigTimeout = null;
            if (timeout == null)
                return;

            try
            {
                timeout.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"释放 Remote Config 超时任务异常. {exception}");
            }
        }

        /// <summary>释放超时任务并阻止迟到的异步结果继续更新状态.</summary>
        public void Dispose()
        {
            if (this._disposed)
                return;

            this._disposed = true;
            this.DisposeDependencyTimeout();
            this.DisposeRemoteConfigTimeout();
        }
    }
}
