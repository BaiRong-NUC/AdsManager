using System.Collections.Generic;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Firebase
{
    /// <summary>游戏业务与默认广告埋点共用的 Unity 主线程发送入口.</summary>
    public static class FirebaseReporter
    {
        internal static UnityFirebaseReporter Shared { get; set; } // 当前 AdsManager 运行周期绑定的授权出口.

        /// <summary>转发一个事件, 未初始化或退出后丢弃, 不缓存补发.</summary>
        /// <param name="name">Firebase 事件名.</param>
        /// <param name="parameters">可选事件参数, 由共享出口校验并转换为 Firebase 标量.</param>
        public static void LogEvent(string name, IReadOnlyDictionary<string, object> parameters = null)
        {
            // 未绑定时不自行创建实例, 避免绕过游戏配置的授权条件.
            var reporter = Shared;
            if (reporter == null)
            {
                AdsLog.Warn($"Firebase 出口未初始化, name={name}, 跳过本次事件.");
                return;
            }

            reporter.LogEvent(name, parameters);
        }

        /// <summary>游戏设置变化时写入属性. 未初始化或退出后的调用直接丢弃.</summary>
        /// <param name="name">属性名称.</param>
        /// <param name="value">当前属性值.</param>
        public static void SetUserProperty(string name, string value) => Shared?.SetUserProperty(name, value);

        /// <summary>按游戏配置的事件名和业务数值申请一次归因上报, 未启动时跳过.</summary>
        /// <param name="name">业务事件名.</param>
        /// <param name="value">待映射的业务值.</param>
        /// <returns>本次实际提交到归因平台时为真.</returns>
        public static bool TrackAttributionEvent(string name, int value) =>
            Shared?.AttributionEvent?.Invoke(name, value) == true;
    }
}
