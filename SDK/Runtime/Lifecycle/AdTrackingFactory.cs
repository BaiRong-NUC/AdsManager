using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;
#if UNITY_5_3_OR_NEWER
using LSFramework.Ads.Tracking.Firebase;
#endif

namespace LSFramework.Ads.Lifecycle
{
    /// <summary>在启动时组装本轮的统计、明细和外部接收器, 由入口持有并释放本地资源.</summary>
    internal static class AdTrackingFactory
    {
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

        /// <summary>先恢复推理历史, 再依次接入可选明细、唯一广告出口及游戏展示订阅.</summary>
        /// <param name="options">本次启动的采集配置, 就绪判断与游戏订阅按投递时动态读取.</param>
        /// <param name="local">本次管理器拥有的明细记录器, 未启用时为空.</param>
        /// <param name="statistics">本次管理器拥有的推理历史, 未启用时为空.</param>
        /// <returns>两种全屏格式共用的采集器.</returns>
        internal static AdTracker Create(AdTrackingOptions options, out AdJsonLinesSink local,
            out AdStatisticsSink statistics)
        {
            // 先恢复统计, 后续外部接收器读取时能看到当前事件.
            local = null;
            statistics = null;
            // 启动时固定同一时钟, 使历史截止时刻、上探登记和发单点位采用相同的时间基准.
            var utcNow = options.UtcNow;
            var sinks = new List<IAdEventSink>();
            if (options.LocalStatistics)
            {
                try
                {
                    var store = options.StatisticsStore ?? new AdStatisticsFileStore(Path.Combine(StorageRoot(), "AdsStatistics"));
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
            if (options.LocalFiles)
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

            // 自定义出口替换自动广告上报, 不影响游戏主动调用公共入口.
            if (options.Sink != null)
                sinks.Add(options.Sink);
#if UNITY_5_3_OR_NEWER
            else
            {
                // 初始化时一次性绑定所有广告点位, 发送时由 FirebaseReporter 动态读取 SDK 与 Firebase 就绪状态.
                sinks.Add(new FirebaseEventSink(FirebaseReporter.LogEvent));
            }
#endif
            // 宿主可在保留默认七点位或使用自定义出口时独立对接点击、关闭与渠道归因.
            if (options.OnShowEvent != null)
                sinks.Add(new AdShowEventSink(options));
            return new AdTracker(utcNow, sinks.ToArray());
        }
    }
}
