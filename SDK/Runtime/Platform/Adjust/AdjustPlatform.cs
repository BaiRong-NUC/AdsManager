#if UNITY_5_3_OR_NEWER
using System;
using System.Globalization;
using System.Threading;
using AdjustSdk;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Platform.Adjust
{
    /// <summary>封装 Adjust 初始化与归因回调, 把厂商类型转换为 SDK 的归因快照.</summary>
    public sealed class AdjustPlatform : IAttributionPlatform
    {
        private SynchronizationContext _context; // 初始化时捕获的 Unity 主线程上下文, 用于切回归因回调.

        /// <summary>按冻结配置初始化 Adjust 并在主线程投递归因快照.</summary>
        /// <param name="config">SDK 冻结的 Adjust 配置.</param>
        /// <param name="attributionChanged">归因快照的业务入口, 可为空.</param>
        public void Initialize(AttributionConfig config, Action<AttributionInfo> attributionChanged)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            // 初始化一定在主线程执行, 保存当前上下文供原生回调跨线程时恢复主线程执行.
            this._context = SynchronizationContext.Current;
            var environment = config.Environment == AttributionEnvironment.Sandbox
                ? AdjustEnvironment.Sandbox
                : AdjustEnvironment.Production;
            var adjustConfig = new AdjustConfig(config.AppToken, environment)
            {
                LogLevel = MapLogLevel(config.LogLevel),
                IsCostDataInAttributionEnabled = config.CostDataEnabled,
                AttributionChangedDelegate = attribution => this.OnAttributionChanged(attributionChanged, attribution)
            };
            AdjustSdk.Adjust.InitSdk(adjustConfig);
        }

        /// <summary>把 Adjust 原生归因对象转换成不可变快照并切回主线程交付.</summary>
        /// <param name="callback">SDK 提供的归因回调入口.</param>
        /// <param name="attribution">Adjust 返回的原始归因对象.</param>
        private void OnAttributionChanged(Action<AttributionInfo> callback, AdjustAttribution attribution)
        {
            if (callback == null)
                return;

            AttributionInfo snapshot;
            try
            {
                // 先复制字段, 防止 Adjust 后续修改原生对象影响延迟到主线程执行的业务回调.
                snapshot = ConvertAttribution(attribution);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Adjust 归因字段转换失败, 忽略本次回调. {exception}");
                return;
            }

            // 原生回调已位于初始化上下文时直接执行, 其他线程通过捕获的 Unity 上下文投递.
            var context = this._context;
            if (context == null || SynchronizationContext.Current == context)
            {
                InvokeSafely(callback, snapshot);
                return;
            }

            try
            {
                context.Post(_ => InvokeSafely(callback, snapshot), null);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Adjust 归因回调切回主线程失败, 本次归因不转交业务. {exception}");
            }
        }

        /// <summary>把 Adjust 归因字段映射为厂商无关快照.</summary>
        /// <param name="attribution">Adjust 返回的归因对象.</param>
        /// <returns>字段完整复制的 SDK 归因对象.</returns>
        private static AttributionInfo ConvertAttribution(AdjustAttribution attribution)
        {
            return new AttributionInfo
            {
                TrackerToken = attribution?.TrackerToken,
                TrackerName = attribution?.TrackerName,
                Network = attribution?.Network,
                Campaign = attribution?.Campaign,
                Adgroup = attribution?.Adgroup,
                Creative = attribution?.Creative,
                ClickLabel = attribution?.ClickLabel,
                CostType = attribution?.CostType,
                CostAmount = attribution?.CostAmount?.ToString(CultureInfo.InvariantCulture),
                CostCurrency = attribution?.CostCurrency
            };
        }

        /// <summary>调用归因业务入口并隔离异常, 避免打断 Adjust 原生回调.</summary>
        /// <param name="callback">SDK 的归因回调入口.</param>
        /// <param name="snapshot">本次转换完成的归因快照.</param>
        private static void InvokeSafely(Action<AttributionInfo> callback, AttributionInfo snapshot)
        {
            try
            {
                callback(snapshot);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Adjust 归因回调转发异常. {exception}");
            }
        }

        /// <summary>把 SDK 日志级别映射为 Adjust 日志级别.</summary>
        /// <param name="level">SDK 归因日志级别.</param>
        /// <returns>Adjust 使用的日志级别.</returns>
        private static AdjustLogLevel MapLogLevel(AttributionLogLevel level)
        {
            return level switch
            {
                AttributionLogLevel.Verbose => AdjustLogLevel.Verbose,
                AttributionLogLevel.Debug => AdjustLogLevel.Debug,
                AttributionLogLevel.Info => AdjustLogLevel.Info,
                AttributionLogLevel.Warn => AdjustLogLevel.Warn,
                AttributionLogLevel.Error => AdjustLogLevel.Error,
                AttributionLogLevel.Assert => AdjustLogLevel.Assert,
                AttributionLogLevel.Suppress => AdjustLogLevel.Suppress,
                _ => AdjustLogLevel.Info
            };
        }

        /// <summary>把已归属的正收入提交给归因平台.</summary>
        /// <param name="adUnitId">实际展示的广告单元.</param>
        /// <param name="network">平台回调的广告网络.</param>
        /// <param name="placement">本次展示原始版位.</param>
        /// <param name="usd">单次美元金额.</param>
        public void TrackRevenue(string adUnitId, string network, string placement, double usd)
        {
            // 来源和货币沿用 Ant 旧 AdjustManager 的 MAX 聚合收入协议.
            var revenue = new AdjustAdRevenue("applovin_max_sdk")
            {
                AdRevenueNetwork = network,
                AdRevenueUnit = adUnitId,
                AdRevenuePlacement = placement
            };
            revenue.SetRevenue(usd, "USD");
            AdjustSdk.Adjust.TrackAdRevenue(revenue);
        }

        /// <summary>向已初始化的归因平台发送一次业务事件.</summary>
        /// <param name="token">由宿主映射出的事件标识, 不写入日志.</param>
        public void TrackEvent(string token) => AdjustSdk.Adjust.TrackEvent(new AdjustEvent(token));
    }
}
#endif
