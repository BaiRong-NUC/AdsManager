using System;
using System.Collections.Generic;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision.Configuration
{
    /// <summary>同一格式的预加载和展示占用共用的单元配置.</summary>
    public sealed class AdUnitConfig
    {
        private readonly AdProbeConfig _probe; // 本格式的动态授权, 与冻结的单元映射分开.
        public AdFormat Format { get; } // 当前配置所属格式.
        internal bool ProbeConfigured => this._probe?.Enabled == true && PriceBoundaries?.Count > 0; // 上探至少需要两个梯度.
        public IReadOnlyList<string> AdUnitIds { get; } // 基准在前, 其后按价格升序排列.
        internal IReadOnlyList<double> PriceBoundaries { get; } // 非基准梯度之间的 eCPM 分界, 空引用表示停用预测.

        /// <summary>为启用的格式绑定按档位排列的广告单元.</summary>
        /// <param name="format">各档所属的广告格式.</param>
        /// <param name="adUnitIds">从基准到最高档排列的单元 ID.</param>
        /// <param name="priceBoundaries">依次为第二个及以后价格梯度的美元 eCPM 下界.</param>
        /// <param name="probe">本格式的上探开关和底价确认, 缺失时只按常规方式备货.</param>
        public AdUnitConfig(
            AdFormat format,
            string[] adUnitIds, double[] priceBoundaries = null, AdProbeConfig probe = null)
        {
            this._probe = probe;
            // 构造已启用的单元表时必须具有可用 Base. 空格式和缺少基准的降级由 AdFlowConfig 处理.
            if (adUnitIds == null || adUnitIds.Length == 0 || string.IsNullOrWhiteSpace(adUnitIds[0]))
                throw new ArgumentException($"{format} 缺少基准单元.", nameof(adUnitIds));

            // 无效梯度不能按下标修补, 否则分界会指向错误单元. 只保留有效 Base, 禁止上探与模型读取.
            Format = format;
            var seen = new HashSet<string>(StringComparer.Ordinal) { adUnitIds[0] };
            for (var level = 1; level < adUnitIds.Length; level++)
            {
                var id = adUnitIds[level];
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                {
                    AdsLog.Warn($"梯度单元为空或重复, format={format}, level={level}, 仅使用基准.");
                    AdUnitIds = Array.AsReadOnly(new[] { adUnitIds[0] });
                    return;
                }
            }

            // 复制数组以固定配置, 防止调用方改动在途请求的档位.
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

        /// <summary>检查该格式的分界和当前地区是否允许主动上探.</summary>
        /// <param name="country">宿主提供的国家名称或代码, 与模型使用相同的规范化规则.</param>
        /// <returns>存在可用梯度且实际底价顺序已确认时为真.</returns>
        public bool CanProbe(string country) => ProbeConfigured && this._probe.Allows(Format, AdCountry.Normalize(country));

        /// <summary>常规选档与提价后的选档共用同一套左闭右开分界.</summary>
        /// <param name="ecpm">已校验的有限非负美元 eCPM.</param>
        /// <returns>命中等值分界时选择较高档位, 缺少有效梯度时使用基准.</returns>
        internal AdTier TierFor(double ecpm)
        {
            if (PriceBoundaries == null)
                return AdTier.Base;

            // 基准在第 1 档, 首个预测梯度从第 2 档开始.
            var tier = AdTier.Base + 1;
            foreach (var boundary in PriceBoundaries)
            {
                if (ecpm < boundary)
                    break;
                tier++;
            }
            return tier;
        }

        /// <summary>把已选定的有效档位转换为本格式的广告单元.</summary>
        /// <param name="tier">从基准开始编号的档位.</param>
        /// <returns>配置冻结时的单元 ID.</returns>
        internal string UnitId(AdTier tier) => AdUnitIds[(int)tier - 1];
    }
}
