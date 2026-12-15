#if UNITY_5_3_OR_NEWER && ADS_FIREBASE_ANALYTICS
using System;
using System.Collections.Generic;
using global::Firebase.Analytics;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Adapters.Runtime.Tracking.Firebase
{
    /// <summary>Unity 项目可共用的 Firebase 出口, 初始化和授权由游戏控制.</summary>
    public sealed class UnityFirebaseReporter
    {
        private readonly Func<bool> _canSend; // 每次发送前检查当前授权及 Firebase 就绪状态.

        /// <summary>绑定动态授权判断, 不自动初始化 Firebase 或开启采集.</summary>
        /// <param name="canSend">仅在游戏已授权且 Firebase 可用时返回 true.</param>
        public UnityFirebaseReporter(Func<bool> canSend)
        {
            this._canSend = canSend ?? throw new ArgumentNullException(nameof(canSend));
        }

        /// <summary>在 Unity 主线程发送一个事件, 未授权时直接丢弃且不补发.</summary>
        /// <param name="name">符合 Analytics 命名约定的事件名.</param>
        /// <param name="parameters">可选参数, 支持字符串、长整数、双精度数及常用数值类型.</param>
        public void LogEvent(string name, IReadOnlyDictionary<string, object> parameters = null)
        {
            try
            {
                // 授权可在运行期间变化, 在创建原生参数之前检查.
                if (!this._canSend())
                    return;
                if (string.IsNullOrWhiteSpace(name) || name.Length > 40 || parameters?.Count > 25)
                {
                    AdsLog.Warn("Firebase 事件名或参数数量无效, 跳过发送.");
                    return;
                }

                // 统一类型转换, 不把金额或整数转为字符串.
                var values = new Parameter[parameters?.Count ?? 0];
                var index = 0;
                if (parameters != null)
                {
                    foreach (var pair in parameters)
                    {
                        if (pair.Value == null)
                            continue;
                        values[index] = ConvertParameter(pair.Key, pair.Value);
                        index++;
                    }
                }
                if (index != values.Length)
                    Array.Resize(ref values, index);
                FirebaseAnalytics.LogEvent(name, values);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Firebase 投递失败, name={name}, 跳过本次事件. {exception}");
            }
        }

        /// <summary>按 Firebase 支持的三种标量类型构造参数.</summary>
        /// <param name="key">参数名.</param>
        /// <param name="value">非空的业务值.</param>
        /// <returns>仅在本次投递中使用的原生参数.</returns>
        private static Parameter ConvertParameter(string key, object value)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 40)
                throw new ArgumentException("Firebase 参数名无效.", nameof(key));
            return value switch
            {
                string text when text.Length <= 100 => new Parameter(key, text),
                bool flag => new Parameter(key, flag ? 1L : 0L),
                int number => new Parameter(key, (long)number),
                long number => new Parameter(key, number),
                float number when !float.IsNaN(number) && !float.IsInfinity(number) => new Parameter(key, (double)number),
                double number when !double.IsNaN(number) && !double.IsInfinity(number) => new Parameter(key, number),
                _ => throw new ArgumentException($"Firebase 参数无效, key={key}.", nameof(value))
            };
        }
    }
}
#endif
