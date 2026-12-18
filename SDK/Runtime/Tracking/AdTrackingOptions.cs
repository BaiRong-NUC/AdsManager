using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Decision.Features;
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
        public IAdDecisionSnapshotSink TrainingSink { get; set; } // 可选训练明细接收器, 独立于游戏和默认广告出口, 后台顺序交付.
        public bool EnableStrategyEvents { get; set; } = true; // 默认自动发送决策和展示机会, 兼容需要关闭这两个点位的宿主.
        public string PolicyVersion { get; set; } // 业务提供的选档策略版本, 与单元配置和模型版本独立.
        public Func<bool> CanSend { get; set; } = () => true; // 默认由游戏获授权后初始化. 绑定训练接收器时须允许在后台读取授权状态.
        public bool LocalStatistics { get; set; } = true; // 默认恢复并更新本地推理历史.
        public IAdStatisticsStore StatisticsStore { get; set; } // 可选的宿主存储, 未指定时按格式写入 JSON.
        public Func<AdFormat, string, double?> FloorUsd { get; set; } // 本地核对的有效底价, 不参与选档.
        public string ConfigVersion { get; set; } // 当前单元配置版本.
        public string ModelVersion { get; set; } // 当前预测模型版本.
        public bool IsTest { get; set; } // 宿主指定的测试流量.
#if UNITY_5_3_OR_NEWER
        internal bool TestTraffic => IsTest || UnityEngine.Application.isEditor || UnityEngine.Debug.isDebugBuild;
#else
        internal bool TestTraffic => true;
#endif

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
        /// <param name="training">管理器在退出时排空的训练队列, 未订阅时为空.</param>
        /// <returns>两种全屏格式共享的采集器.</returns>
        internal AdTracker Create(out AdJsonLinesSink local, out AdStatisticsSink statistics, out AdTrainingDispatcher training)
        {
            // 先恢复统计, 后续外部接收器读取时能看到当前事件.
            local = null;
            statistics = null;
            training = null;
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
            var receiver = TrainingSink;
            if (Sink != null)
            {
                // 同一实例重复配置时只按训练接收器绑定, 避免同步重复写入和绕过授权.
                if (!ReferenceEquals(Sink, receiver))
                    sinks.Add(Sink);
                else
                    AdsLog.Warn("同一实例同时配置为 Sink 和 TrainingSink, 仅按训练接收器交付.");
            }
#if UNITY_5_3_OR_NEWER
            else
            {
                // 初始化时一次性绑定所有广告点位, 首轮决策和后续回调共用授权入口.
                sinks.Add(FirebaseEventSink.CreateMax(FirebaseReporter.LogEvent, EnableStrategyEvents));
            }
#endif
            // 训练队列始终独立于广告上报和本地统计, 单个接收器创建失败不影响其他入口.
            if (receiver != null)
            {
                try
                {
                    training = new AdTrainingDispatcher(receiver, () => CanSend?.Invoke() == true);
                    sinks.Add(training);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"训练队列创建失败, 本次仅使用其他出口. {exception}");
                }
            }
            return new AdTracker(sinks.ToArray());
        }
    }
}
