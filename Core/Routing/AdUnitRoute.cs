using System;
using System.Collections.Generic;
using LSFramework.Ads.Configuration;
using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Routing
{
    /// <summary>同一格式的预加载和展示占用共用的单元配置.</summary>
    public sealed class AdUnitRoute
    {
        public AdFormat Format { get; }
        public IReadOnlyList<string> AdUnitIds { get; }
        internal AdStartupPreloadMode StartupMode { get; }
        internal int HighestLevel => AdUnitIds.Count - 1;

        /// <summary>保存按价格档位从低到高排列的广告单元.</summary>
        /// <param name="format">各档所属的广告格式.</param>
        /// <param name="adUnitIds">单元 ID 数组, 下标 0 是基准档.</param>
        public AdUnitRoute(AdFormat format, string[] adUnitIds)
            : this(format, adUnitIds, AdStartupPreloadMode.HighestOnly)
        {
        }

        /// <summary>为启用的格式绑定单元和 SDK 就绪时使用的加载模式.</summary>
        /// <param name="format">各档所属的广告格式.</param>
        /// <param name="adUnitIds">从基准到最高档排列的单元 ID.</param>
        /// <param name="startupMode">该格式首轮预加载的档位组合.</param>
        internal AdUnitRoute(AdFormat format, string[] adUnitIds, AdStartupPreloadMode startupMode)
        {
            // 启动前报告配置错误, 避免未知模式产生意外的请求数.
            if (startupMode != AdStartupPreloadMode.HighestOnly && startupMode != AdStartupPreloadMode.BaseAndHighest)
            {
                throw new ArgumentOutOfRangeException(nameof(startupMode), startupMode, $"{format} 的启动预加载模式无效.");
            }

            // 已启用的格式至少需要一个基准单元.
            if (adUnitIds == null || adUnitIds.Length == 0)
            {
                throw new ArgumentException($"{format} 缺少基准单元.", nameof(adUnitIds));
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var level = 0; level < adUnitIds.Length; level++)
            {
                var id = adUnitIds[level];
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                {
                    throw new ArgumentException($"{format} 档位 {level} 的 ID 为空或重复.", nameof(adUnitIds));
                }
            }

            // 复制数组以固定配置, 防止调用方改动在途请求的档位.
            Format = format;
            StartupMode = startupMode;
            AdUnitIds = Array.AsReadOnly((string[])adUnitIds.Clone());
        }
    }
}
