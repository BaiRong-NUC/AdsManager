using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Adapters.Runtime.Tracking.Local;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Samples;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Host.Unity.Tracking
{
    /// <summary>宿主分别控制文件和外部接收器, 不在 SDK 内初始化远程服务.</summary>
    public sealed class AdTrackingOptions
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public bool LocalFiles { get; set; } = true; // 开发环境默认记录详细事件.
#else
        public bool LocalFiles { get; set; } // 正式环境由宿主明确开启.
#endif
        public IAdEventSink Sink { get; set; } // 由宿主拥有的可选分析接收器.
        public AdSampleSource Samples { get; } = new AdSampleSource(); // 游戏提供的有效环境及底价.

        /// <summary>在核心首次推理前绑定输出, 文件失败时保留远程接收器.</summary>
        /// <param name="local">本次管理器拥有的记录器.</param>
        /// <returns>两种全屏格式共享的采集器.</returns>
        internal AdTracker Create(out AdJsonLinesSink local)
        {
            local = null;
            var sinks = new List<IAdEventSink>();
            if (LocalFiles)
            {
                try
                {
#if UNITY_5_3_OR_NEWER
                    var root = UnityEngine.Application.persistentDataPath;
#else
                    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdsManager");
#endif
                    local = new AdJsonLinesSink(Path.Combine(root, "AdsTracking"));
                    sinks.Add(local);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"创建本地采集器失败, 继续初始化广告. {exception}");
                }
            }

            // 只转发给游戏显式配置的接收器, 不自动上报.
            if (Sink != null)
                sinks.Add(Sink);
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
            value.StrategyVersion ??= "rule-v1";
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
