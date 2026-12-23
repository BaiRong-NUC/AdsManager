using System;
using System.Collections.Generic;
using System.IO;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Storage.Statistics;
using LSFramework.Ads.Tracking.Analytics;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;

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

        /// <summary>选择本轮唯一远程出口, 共享初始化适配器, 所有发送在回调时读取就绪状态.</summary>
        /// <param name="config">宿主原始配置, 只在启动阶段读取收入参数.</param>
        /// <param name="firebase">本次启动已选用的 Firebase 发送契约.</param>
        /// <param name="attribution">本次启动已选用的归因平台.</param>
        /// <param name="store">首次版本和未达阈值余额共用的存储.</param>
        /// <param name="state">当前运行时可见的就绪状态.</param>
        /// <param name="reporter">由统一入口绑定的游戏业务上报出口.</param>
        /// <returns>自定义接收器或默认事件映射器, 离线无采集时允许为空.</returns>
        internal static IAdEventSink CreateOutput(AdsConfig config, IFirebaseAnalytics firebase,
            IAttributionPlatform attribution, IAdKeyValueStore store, Func<AdSdkState> state,
            out UnityFirebaseReporter reporter)
        {
            // 自定义接收器替换包括补充收入在内的完整广告出口, 游戏的主动事件仍可独立投递.
            var options = config.Tracking;
            reporter = new UnityFirebaseReporter(() => state().FirebaseReady && options.CanSend?.Invoke() == true, firebase)
            {
                // 本地调试只记录 SDK 默认出口的成功调用, 自定义接收器自行决定如何提供证据.
                LogAdReceipts = options.Sink == null && options.LocalFiles
            };
            if (options.Sink != null)
                return options.Sink;
#if !UNITY_5_3_OR_NEWER
            // 普通 .NET 测试沿用无隐式采集的入口. 显式配置补充收入时向内存平台验证完整链路.
            if (config.Revenue == null)
                return null;
#endif
            var output = new FirebaseEventSink(reporter.LogEvent);
            var revenue = config.Revenue;
            if (revenue == null)
                return output;

            try
            {
                // 归因平台允许独立就绪, Firebase 尚未成功时仍可记录当前已归属的正收入.
                var accumulator = new AdRevenueAccumulator(store, revenue.BalanceKey, revenue.ThresholdUsd);
                output.AdditionalRevenue = new AdRevenueMapper(reporter, (unit, network, placement, usd) =>
                {
                    if (state().AttributionReady && options.CanSend?.Invoke() == true)
                        attribution.TrackRevenue(unit, network, placement, usd);
                }, accumulator).Track;
            }
            catch (ArgumentException exception)
            {
                AdsLog.Warn($"收入累计配置无效, 只保留标准广告出口. {exception}");
            }
            return output;
        }

        /// <summary>先恢复推理历史, 再依次接入可选明细、唯一广告出口及游戏展示订阅.</summary>
        /// <param name="options">本次启动的采集配置, 就绪判断与游戏订阅按投递时动态读取.</param>
        /// <param name="adSink">本次初始化选中的广告出口, 自定义接收器优先.</param>
        /// <param name="local">本次管理器拥有的明细记录器, 未启用时为空.</param>
        /// <param name="statistics">本次管理器拥有的推理历史, 未启用时为空.</param>
        /// <returns>两种全屏格式共用的采集器.</returns>
        internal static AdTracker Create(AdTrackingOptions options, IAdEventSink adSink, out AdJsonLinesSink local,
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

            // 记录本次初始化实际采用的开关. 同版本的正式包和观测包可以覆盖安装, 宿主也可以覆盖构建默认值.
            var localFiles = options.LocalFiles;
            AdsLog.Info($"本地明细, Tracking.LocalFiles={localFiles}.");
            if (localFiles)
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
            if (adSink != null)
                sinks.Add(adSink);
            // 宿主可在保留默认七点位或使用自定义出口时独立对接点击、关闭与渠道归因.
            if (options.OnShowEvent != null)
                sinks.Add(new AdShowEventSink(options));
            return new AdTracker(utcNow, sinks.ToArray());
        }
    }
}
