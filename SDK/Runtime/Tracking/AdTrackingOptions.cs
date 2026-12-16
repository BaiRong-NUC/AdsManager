using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Tracking.Firebase;
#endif

namespace LSFramework.Ads.Tracking
{
    /// <summary>宿主分别控制文件和外部接收器, 不在 SDK 内初始化远程服务.</summary>
    public sealed class AdTrackingOptions
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public bool LocalFiles { get; set; } = true; // 开发环境默认记录详细事件.
#else
        public bool LocalFiles { get; set; } // 正式环境由宿主明确开启.
#endif
        public IAdEventSink Sink { get; set; } // 自定义接收器替换默认 Firebase 出口, 防止同笔收益重复上报.
#if UNITY_5_3_OR_NEWER
        public Func<bool> CanSend { get; set; } = () => true; // 默认由游戏在授权且 Firebase 就绪后初始化, 可另行绑定动态授权检查.
#endif
        public bool LocalStatistics { get; set; } = true; // 默认恢复并更新本地推理历史.
        public IAdStatisticsStore StatisticsStore { get; set; } // 可选的宿主存储, 未指定时按格式写入 JSON.
        public AdSampleSource Samples { get; } = new AdSampleSource(); // 游戏提供的有效环境及底价.

        /// <summary>仅在启用本地输出时读取宿主路径.</summary>
        /// <returns>当前应用的持久化根目录.</returns>
        private static string StorageRoot()
        {
#if UNITY_5_3_OR_NEWER
            return UnityEngine.Application.persistentDataPath;
#else
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdsManager");
#endif
        }

        /// <summary>在核心首次推理前绑定输出, 文件失败时保留远程接收器.</summary>
        /// <param name="local">本次管理器拥有的记录器.</param>
        /// <param name="statistics">管理器拥有的统计接收器, 未启用时为空.</param>
        /// <returns>两种全屏格式共享的采集器.</returns>
        internal AdTracker Create(out AdJsonLinesSink local, out AdStatisticsSink statistics)
        {
            // 先恢复统计, 后续外部接收器读取时能看到当前事件.
            local = null;
            statistics = null;
            var sinks = new List<IAdEventSink>();
            if (LocalStatistics)
            {
                try
                {
                    var store = StatisticsStore ?? new AdStatisticsFileStore(Path.Combine(StorageRoot(), "AdsStatistics"));
                    statistics = new AdStatisticsSink(store);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"创建统计存储失败, 本次仅使用内存统计. {exception}");
                    statistics = new AdStatisticsSink();
                }
                sinks.Add(statistics);
            }

            // 完整事件明细有独立的文件开关.
            if (LocalFiles)
            {
                try
                {
                    local = new AdJsonLinesSink(Path.Combine(StorageRoot(), "AdsTracking"));
                    sinks.Add(local);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"创建本地采集器失败, 继续初始化广告. {exception}");
                }
            }

#if UNITY_5_3_OR_NEWER
            // 游戏主动埋点和默认广告出口共用一个实例, 每次发送重新检查授权.
            FirebaseReporter.Shared = new UnityFirebaseReporter(() => CanSend?.Invoke() == true);
#endif
            // 自定义出口替换自动广告上报, 不影响游戏主动调用公共入口.
            if (Sink != null)
                sinks.Add(Sink);
#if UNITY_5_3_OR_NEWER
            else
            {
                sinks.Add(FirebaseEventSink.CreateMax(FirebaseReporter.LogEvent));
            }
#endif
            return new AdTracker(sinks.ToArray());
        }

        /// <summary>补齐宿主能直接读取的非身份信息.</summary>
        /// <returns>保留游戏提供的实际底价、分层和版本.</returns>
        internal AdSampleSource BindSamples()
        {
            return new AdSampleSource
            {
                Environment = ReadEnvironment,
                Player = Samples.Player,
                FloorUsd = Samples.FloorUsd
            };
        }

        /// <summary>在主线程读取当前环境, 不用系统语言推断国家.</summary>
        /// <returns>当前可见的业务及设备字段.</returns>
        private AdEnvironment ReadEnvironment()
        {
            var value = Samples.Environment?.Invoke() ?? default;
#if UNITY_5_3_OR_NEWER
            value.AppVersion ??= UnityEngine.Application.version;
            value.Platform ??= UnityEngine.Application.platform.ToString();
            value.OsVersion ??= UnityEngine.SystemInfo.operatingSystem;
            value.DeviceModel ??= UnityEngine.SystemInfo.deviceModel;
            value.NetworkType ??= UnityEngine.Application.internetReachability.ToString();
            if (UnityEngine.Application.isEditor || UnityEngine.Debug.isDebugBuild)
                value.IsTest = true;
#else
            value.IsTest = true;
#endif
            return value;
        }
    }
}
