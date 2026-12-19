using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Tracking.Firebase;
#endif

namespace LSFramework.Ads.Tracking
{
    /// <summary>宿主分别控制文件和外部接收器, 不在 SDK 内初始化远程服务.</summary>
    public sealed class AdTrackingOptions
    {
#if UNITY_5_3_OR_NEWER
        private bool? _localFiles; // 宿主显式设置的本地明细开关, 空值沿用运行环境默认值.
        private static bool DevelopmentBuild => UnityEngine.Application.isEditor || UnityEngine.Debug.isDebugBuild;

        // Unity 运行时判断开发包. 延迟到读取配置时再访问引擎, 允许游戏在配置构造后显式关闭明细.
        public bool LocalFiles
        {
            get => this._localFiles ?? DevelopmentBuild;
            set => this._localFiles = value;
        }
#else
        public bool LocalFiles { get; set; } // 离线模拟仅在用例显式开启时写入明细.
#endif
        public IAdEventSink Sink { get; set; } // 自定义接收器替换默认 Firebase 出口, 防止同笔收益重复上报.
        public Action<AdEvent> OnShowEvent { get; set; } // 游戏订阅已确认的展示、点击、正常关闭与已归属收益, 用于独立的业务统计.
        public string PolicyVersion { get; set; } // 业务提供的选档策略版本, 与单元配置和模型版本独立.
        public Func<bool> CanSend { get; set; } = () => true; // 每次投递默认 Firebase 出口或宿主展示订阅前重新检查授权和就绪状态.
        public bool LocalStatistics { get; set; } = true; // 默认恢复并更新本地推理历史.
        public IAdStatisticsStore StatisticsStore { get; set; } // 可选的宿主存储, 未指定时按格式写入 JSON.
        public Func<AdFormat, string, double?> FloorUsd { get; set; } // 本地核对的有效底价, 不参与选档.
        public string ConfigVersion { get; set; } // 当前单元配置版本.
        public string ModelVersion { get; set; } // 自定义预测函数的版本, 内置模型自动使用文件版本.
        public bool IsTest { get; set; } // 宿主指定的测试流量.
        internal Func<long> UtcNow { private get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // 统计与事件共用的 UTC 毫秒时钟.
#if UNITY_5_3_OR_NEWER
        internal bool TestTraffic => IsTest || DevelopmentBuild;
#else
        internal bool TestTraffic => true;
#endif

        /// <summary>按现有分发顺序通知宿主, 业务回调异常由 AdTracker 独立处理.</summary>
        private sealed class ShowEventSink : IAdEventSink
        {
            private readonly AdTrackingOptions _options; // 每次投递重新读取游戏授权状态和订阅回调.

            /// <summary>绑定此次初始化的游戏统计配置.</summary>
            /// <param name="options">持有授权检查与业务订阅的配置.</param>
            internal ShowEventSink(AdTrackingOptions options)
            {
                this._options = options;
            }

            /// <summary>只交付原展示可以确认的业务事件. 未展示即关闭的机会没有展示时长.</summary>
            /// <param name="adEvent">已经固定真实库存、对局与展示标识的事件快照.</param>
            public void Track(AdEvent adEvent)
            {
                // 正常关闭与点击需要从确认展示起计时. 收益即使晚于关闭也按原展示交付.
                var deliver = adEvent.EventType switch
                {
                    AdEventType.ShowSucceeded => true,
                    AdEventType.ShowClicked => true,
                    AdEventType.ShowClosed => adEvent.Data.ShowDurationMs.HasValue,
                    AdEventType.RevenuePaid => true,
                    _ => false
                };

                // 与自定义广告出口分开检查授权, 游戏接收业务事件无需重新发送 SDK 七个点位.
                if (deliver && this._options.CanSend?.Invoke() == true)
                    this._options.OnShowEvent?.Invoke(adEvent);
            }
        }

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
            // 启动时固定同一时钟, 使历史截止时刻、上探登记和发单点位采用相同的时间基准.
            var utcNow = UtcNow;
            var sinks = new List<IAdEventSink>();
            if (LocalStatistics)
            {
                try
                {
                    var store = StatisticsStore ?? new AdStatisticsFileStore(Path.Combine(StorageRoot(), "AdsStatistics"));
                    statistics = new AdStatisticsSink(store, utcNow);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"创建统计存储失败, 本次仅使用内存统计. {exception}");
                    statistics = new AdStatisticsSink(utcNow: utcNow);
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
                // 初始化时一次性绑定所有广告点位, 首轮决策和后续回调共用授权入口.
                sinks.Add(new FirebaseEventSink(FirebaseReporter.LogEvent));
            }
#endif
            // 宿主可在保留默认七点位或使用自定义出口时独立对接点击、关闭与渠道归因.
            if (OnShowEvent != null)
                sinks.Add(new ShowEventSink(this));
            return new AdTracker(utcNow, sinks.ToArray());
        }
    }
}
