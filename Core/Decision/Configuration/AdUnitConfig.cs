using System;
using System.Collections.Generic;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision.Configuration
{
    /// <summary>同一格式的预加载和展示占用共用的单元配置.</summary>
    public sealed class AdUnitConfig
    {
        public AdFormat Format { get; } // 当前配置所属格式.
        public IReadOnlyList<string> AdUnitIds { get; } // 基准在前, 其后按价格升序排列.
        internal IReadOnlyList<double> PriceBoundaries { get; } // 非基准梯度之间的 eCPM 分界, 空引用表示停用预测.

        /// <summary>为启用的格式绑定按档位排列的广告单元.</summary>
        /// <param name="format">各档所属的广告格式.</param>
        /// <param name="adUnitIds">从基准到最高档排列的单元 ID.</param>
        /// <param name="priceBoundaries">依次为第二个及以后价格梯度的美元 eCPM 下界.</param>
        public AdUnitConfig(
            AdFormat format,
            string[] adUnitIds, double[] priceBoundaries = null)
        {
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
            AdUnitIds = Array.AsReadOnly((string[])adUnitIds.Clone());

            // 基准不参与价格分段. 只有一个梯度时无需提供分界.
            if (adUnitIds.Length == 1)
                return;
            var boundaries = priceBoundaries ?? Array.Empty<double>();
            if (boundaries.Length != adUnitIds.Length - 2)
            {
                AdsLog.Warn($"价格分界数量不匹配, format={format}, 仅使用基准.");
                return;
            }
            var previous = 0d;
            foreach (var boundary in boundaries)
            {
                if (!(boundary > previous && boundary <= double.MaxValue))
                {
                    AdsLog.Warn($"价格分界必须有限且严格递增, format={format}, 仅使用基准.");
                    return;
                }
                previous = boundary;
            }
            PriceBoundaries = Array.AsReadOnly((double[])boundaries.Clone());
        }

        /// <summary>把已选定的有效档位转换为本格式的广告单元.</summary>
        /// <param name="tier">从基准开始编号的档位.</param>
        /// <returns>配置冻结时的单元 ID.</returns>
        internal string UnitId(AdTier tier) => AdUnitIds[(int)tier - 1];
    }
}
