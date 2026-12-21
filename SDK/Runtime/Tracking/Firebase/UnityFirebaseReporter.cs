using System;
using System.Collections.Generic;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Firebase
{
    /// <summary>事件与用户属性的发送条件和异常隔离, 原生类型转换交给平台适配器.</summary>
    public sealed class UnityFirebaseReporter
    {
        private readonly Func<bool> _canSend; // 每次投递前重新读取平台状态和宿主过滤器.
        private readonly IFirebaseAnalytics _platform; // 仅持有发送契约, 无法启动第三方 SDK.

        internal Func<string, int, bool> AttributionEvent { get; set; } // 本次归因运行时的独立就绪与去重入口.

        /// <summary>绑定本次运行的共享发送条件和平台出口.</summary>
        /// <param name="canSend">平台可用且当前允许投递时返回 true.</param>
        /// <param name="platform">初始化模块使用的同一平台实例.</param>
        public UnityFirebaseReporter(Func<bool> canSend, IFirebaseAnalytics platform)
        {
            this._canSend = canSend ?? throw new ArgumentNullException(nameof(canSend));
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
        }

        /// <summary>在 Unity 主线程发送一个事件, 未授权时直接丢弃且不补发.</summary>
        /// <param name="name">符合 Analytics 命名约定的事件名.</param>
        /// <param name="parameters">可选参数, 支持字符串、长整数、双精度数及常用数值类型.</param>
        public void LogEvent(string name, IReadOnlyDictionary<string, object> parameters = null) =>
            TryLogEvent(name, parameters);

        /// <summary>投递一次并返回平台是否受理, 供阈值累计判断当次收入是否可计入.</summary>
        /// <param name="name">事件名称.</param>
        /// <param name="parameters">待发送的事件字段.</param>
        /// <returns>就绪判断允许且平台调用正常返回时为真.</returns>
        internal bool TryLogEvent(string name, IReadOnlyDictionary<string, object> parameters)
        {
            try
            {
                // 授权可在运行期间变化, 在创建原生参数之前检查.
                if (!this._canSend())
                    return false;
                if (string.IsNullOrWhiteSpace(name) || name.Length > 40 || parameters?.Count > 25)
                {
                    AdsLog.Warn("Firebase 事件名或参数数量无效, 跳过发送.");
                    return false;
                }

                // 类型映射留在平台实现中, 离线测试可注入内存接收器.
                this._platform.LogEvent(name, parameters);
                return true;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 投递失败, name={name}, 跳过本次事件. {exception}");
                return false;
            }
        }

        /// <summary>使用与事件相同的就绪检查写入属性, 单项失败不打断业务.</summary>
        /// <param name="name">游戏属性名.</param>
        /// <param name="value">属性值, 空引用按空字符串处理.</param>
        public void SetUserProperty(string name, string value)
        {
            try
            {
                if (this._canSend() && !string.IsNullOrWhiteSpace(name))
                    this._platform.SetUserProperty(name, value ?? string.Empty);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 属性投递失败, name={name}. {exception}");
            }
        }
    }
}
