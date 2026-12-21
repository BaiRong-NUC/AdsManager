using System;
using System.Collections.Generic;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Platform.Attribution
{
    /// <summary>编排归因平台初始化、首次有效归因去重、用户属性同步与业务回调.</summary>
    public sealed class AttributionBootstrap : IDisposable
    {
        private readonly IAttributionPlatform _platform; // 厂商无关归因平台适配器.
        private readonly AttributionConfig _config; // 初始化时冻结的归因配置.
        private readonly Action<string, string> _setUserProperty; // Firebase 用户属性写入入口, 未就绪时由下游丢弃.
        private readonly Action<string, IReadOnlyDictionary<string, object>> _logEvent; // 可选的 Firebase 事件出口.
        private readonly HashSet<string> _sent = new HashSet<string>(StringComparer.Ordinal); // 按 Token 隔离重复提交及平台同步重入.
        private readonly IAdKeyValueStore _store; // 兼容已安装版本的唯一事件标记.
        private readonly Func<bool> _canSend; // 宿主可动态过滤业务事件.
        private AttributionInfo _attribution; // 本进程首次非空归因的字段快照.
        private bool _started; // 防止重复初始化归因平台.
        private bool _disposed; // 释放后忽略迟到回调.
        private bool _firebasePropertiesApplied; // Firebase 就绪时是否已完成默认属性同步.

        /// <summary>归因平台初始化调用成功并允许后续事件和收入上报时为 true.</summary>
        public bool IsReady { get; private set; }

        /// <summary>归因配置缺失或初始化失败原因, 成功时为空.</summary>
        public string Error { get; private set; }

        /// <summary>本进程是否已经接收到首次非空归因.</summary>
        public bool HasAttribution { get; private set; }

        /// <summary>归因就绪状态或首次归因到达时触发.</summary>
        public event Action Changed;

        /// <summary>绑定归因平台、冻结配置和下游用户属性/事件出口.</summary>
        /// <param name="platform">实现厂商初始化和归因回调的适配器.</param>
        /// <param name="config">初始化时冻结的归因配置.</param>
        /// <param name="setUserProperty">Firebase 用户属性写入方法, 可为空.</param>
        /// <param name="logEvent">Firebase 事件写入方法, 可为空.</param>
        /// <param name="store">去重存储, 无存储时仅进行本次进程去重.</param>
        /// <param name="canSend">可选的宿主发送条件.</param>
        public AttributionBootstrap(
            IAttributionPlatform platform,
            AttributionConfig config,
            Action<string, string> setUserProperty = null,
            Action<string, IReadOnlyDictionary<string, object>> logEvent = null,
            IAdKeyValueStore store = null,
            Func<bool> canSend = null)
        {
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
            this._config = config ?? throw new ArgumentNullException(nameof(config));
            this._setUserProperty = setUserProperty;
            this._logEvent = logEvent;
            this._store = store;
            this._canSend = canSend;
        }

        /// <summary>按宿主提供的映射查找唯一事件, 仅在平台受理成功后保存持久化标记.</summary>
        /// <param name="name">宿主业务事件名.</param>
        /// <param name="value">业务值, 例如主线通关关号.</param>
        /// <returns>实际提交一笔此前未发送的事件时为真.</returns>
        internal bool TrackEvent(string name, int value)
        {
            if (this._disposed || !IsReady || string.IsNullOrWhiteSpace(name))
                return false;

            string token;
            string key;
            try
            {
                // 兼容旧版 PlayerPrefs.SetInt 标记. 查询异常时禁止猜测是否已经上报.
                if (this._canSend != null && !this._canSend())
                    return false;
                token = this._config.ResolveEventToken?.Invoke(name, value);
                if (string.IsNullOrWhiteSpace(token))
                    return false;
                key = "adjust_event_sent_" + token;
                if (this._store?.HasKey(key) == true || !this._sent.Add(token))
                    return false;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"归因事件映射或去重查询失败, name={name}, 跳过发送. {exception}");
                return false;
            }

            // 标记先占用以防同步重入. 只有发送失败才归还资格, 不能因存储异常在本进程重复发送.
            try
            {
                this._platform.TrackEvent(token);
            }
            catch (Exception exception)
            {
                this._sent.Remove(token);
                AdsLog.Warn($"归因事件调用失败, name={name}, 允许下次重试. {exception}");
                return false;
            }
            try
            {
                this._store?.SetString(key, "1");
                this._store?.Save();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"归因事件已提交, 持久化标记失败, name={name}, 继续使用进程去重. {exception}");
            }
            return true;
        }

        /// <summary>校验配置并调用一次归因平台初始化, 失败只更新状态不抛出.</summary>
        public void Start()
        {
            // 每个平台每次运行只允许初始化一次.
            if (this._disposed || this._started)
                return;
            this._started = true;

            // 缺少 App Token 时明确记录配置缺失, 不向平台传入无效配置.
            if (string.IsNullOrWhiteSpace(this._config.AppToken))
            {
                this.Fail("Adjust AppToken 缺失, 跳过归因初始化.");
                return;
            }

            try
            {
                this._platform.Initialize(this._config, this.OnPlatformAttribution);
                if (this._disposed)
                    return;
                this.IsReady = true;
                this.Error = null;
                AdsLog.Info("归因平台初始化调用完成, 等待归因回调.");
                this.NotifyChanged();
            }
            catch (Exception exception)
            {
                this.Fail($"Adjust 初始化失败. {exception}");
            }
        }

        /// <summary>在 Firebase 就绪时写入归因初始属性和当前归因值, 整个运行周期只同步一次默认值.</summary>
        public void ApplyFirebaseUserProperties()
        {
            if (this._disposed || this._firebasePropertiesApplied)
                return;
            this._firebasePropertiesApplied = true;

            // 先写宿主提供的初始属性, 再按绑定表覆盖为当前归因或默认占位值.
            var provider = this._config.InitialUserProperties;
            if (provider != null)
            {
                IReadOnlyDictionary<string, string> properties = null;
                try
                {
                    properties = provider();
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"读取归因初始用户属性失败, 继续写入绑定默认值. {exception}");
                }

                if (properties != null)
                {
                    foreach (var pair in properties)
                    {
                        if (!string.IsNullOrWhiteSpace(pair.Key))
                            this.WriteUserProperty(pair.Key, pair.Value ?? string.Empty);
                    }
                }
            }

            this.SyncAttributionBindings(this._attribution);
        }

        /// <summary>平台归因回调入口, 只处理本进程首次非空归因.</summary>
        /// <param name="attribution">平台转交的归因信息, 可能为空或缺少部分字段.</param>
        private void OnPlatformAttribution(AttributionInfo attribution)
        {
            if (this._disposed || attribution == null)
                return;

            // 平台对象可能在回调后继续被修改, 保存一份字段快照用于后续属性同步.
            var snapshot = attribution.Clone();
            if (!HasAnyField(snapshot))
            {
                AdsLog.Warn("归因回调没有任何字段, 本次忽略.");
                return;
            }
            if (this.HasAttribution)
            {
                AdsLog.Info("已处理首次归因, 本次重复回调忽略.");
                return;
            }

            this.HasAttribution = true;
            this._attribution = snapshot;

            // 依次同步属性、发送旧口径归因事件并通知业务且只通知一次.
            this.SyncAttributionBindings(snapshot);
            this.LogAdjustCallback(snapshot);
            try
            {
                this._config.OnAttribution?.Invoke(snapshot.Clone());
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"归因业务回调异常, 本次归因不会重复通知. {exception}");
            }

            this.NotifyChanged();
        }

        /// <summary>按配置的绑定表把归因字段解析为 Firebase 用户属性.</summary>
        /// <param name="attribution">当前首次归因, 尚未收到时为空以写入默认值.</param>
        private void SyncAttributionBindings(AttributionInfo attribution)
        {
            if (this._config.UserPropertyBindings == null)
                return;

            foreach (var binding in this._config.UserPropertyBindings)
            {
                if (binding == null || string.IsNullOrWhiteSpace(binding.PropertyName))
                    continue;

                string value;
                try
                {
                    value = binding.Resolve(attribution);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"归因用户属性解析失败, property={binding.PropertyName}. {exception}");
                    continue;
                }

                if (value != null)
                    this.WriteUserProperty(binding.PropertyName, value);
            }
        }

        /// <summary>按旧 MsgLogger.SetAdjustCallback 的参数口径发送 ls_adjust_callback.</summary>
        /// <param name="attribution">首次归因的不可变快照.</param>
        private void LogAdjustCallback(AttributionInfo attribution)
        {
            if (this._logEvent == null)
                return;

            // 空文本字段沿用旧口径写 null, 成本类型和币种保留空字符串.
            var parameters = new Dictionary<string, object>
            {
                ["ad_group"] = ValueOrNull(attribution.Adgroup),
                ["campaign"] = ValueOrNull(attribution.Campaign),
                ["network"] = ValueOrNull(attribution.Network),
                ["creative"] = ValueOrNull(attribution.Creative),
                ["cost_type"] = attribution.CostType ?? string.Empty,
                ["cost_amount"] = ValueOrNull(attribution.CostAmount),
                ["cost_currency"] = attribution.CostCurrency ?? string.Empty
            };

            try
            {
                this._logEvent("ls_adjust_callback", parameters);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"ls_adjust_callback 事件发送失败, 继续业务回调. {exception}");
            }
        }

        /// <summary>转发一次用户属性写入, 下游失败只记录告警.</summary>
        /// <param name="name">用户属性名.</param>
        /// <param name="value">用户属性值.</param>
        private void WriteUserProperty(string name, string value)
        {
            if (this._setUserProperty == null)
                return;

            try
            {
                this._setUserProperty(name, value ?? string.Empty);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"归因用户属性写入异常, name={name}. {exception}");
            }
        }

        /// <summary>检查归因对象是否至少包含一个非空字段.</summary>
        /// <param name="attribution">平台回调的归因字段快照.</param>
        /// <returns>存在任意非空字段时为 true.</returns>
        private static bool HasAnyField(AttributionInfo attribution)
        {
            return !string.IsNullOrEmpty(attribution.TrackerToken)
                || !string.IsNullOrEmpty(attribution.TrackerName)
                || !string.IsNullOrEmpty(attribution.Network)
                || !string.IsNullOrEmpty(attribution.Campaign)
                || !string.IsNullOrEmpty(attribution.Adgroup)
                || !string.IsNullOrEmpty(attribution.Creative)
                || !string.IsNullOrEmpty(attribution.ClickLabel)
                || !string.IsNullOrEmpty(attribution.CostType)
                || !string.IsNullOrEmpty(attribution.CostAmount)
                || !string.IsNullOrEmpty(attribution.CostCurrency);
        }

        /// <summary>把空字符串替换为旧事件口径的 null 占位文本.</summary>
        /// <param name="value">归因字段原值.</param>
        /// <returns>非空原值或字符串 null.</returns>
        private static string ValueOrNull(string value) => string.IsNullOrEmpty(value) ? "null" : value;

        /// <summary>记录配置缺失或初始化失败并通知状态变化.</summary>
        /// <param name="message">对外公开的失败原因.</param>
        private void Fail(string message)
        {
            if (this._disposed)
                return;

            AdsLog.Error(message);
            this.IsReady = false;
            this.Error = message;
            this.NotifyChanged();
        }

        /// <summary>创建归因状态变化通知, 订阅方异常不打断初始化流程.</summary>
        private void NotifyChanged()
        {
            try
            {
                this.Changed?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"归因状态通知异常, 继续初始化. {exception}");
            }
        }

        /// <summary>释放后忽略平台迟到的归因回调.</summary>
        public void Dispose()
        {
            this._disposed = true;
        }
    }
}
