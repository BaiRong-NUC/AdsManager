using System;
using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Routing
{
    /// <summary>同一格式的预加载和展示占用共用的单元配置.</summary>
    public sealed class AdUnitRoute
    {
        public AdFormat Format { get; }
        public string TargetAdUnitId { get; }
        public string FallbackAdUnitId { get; }

        /// <summary>配置该格式优先使用的单元和兜底单元.</summary>
        /// <param name="format">两个单元所属的广告格式.</param>
        /// <param name="targetAdUnitId">优先使用的广告单元 ID.</param>
        /// <param name="fallbackAdUnitId">目标不可用时使用的广告单元 ID.</param>
        public AdUnitRoute(AdFormat format, string targetAdUnitId, string fallbackAdUnitId)
        {
            // 两个候选必须能够独立加载和占用, 配置时排除空 ID 和重复 ID.
            if (string.IsNullOrWhiteSpace(targetAdUnitId))
            {
                throw new ArgumentException("目标广告单元 ID 不能为空.", nameof(targetAdUnitId));
            }

            if (string.IsNullOrWhiteSpace(fallbackAdUnitId) || fallbackAdUnitId == targetAdUnitId)
            {
                throw new ArgumentException("兜底广告单元 ID 须非空且与目标不同.", nameof(fallbackAdUnitId));
            }

            // 固定候选顺序, 使加载和展示都使用相同的格式与单元 ID.
            Format = format;
            TargetAdUnitId = targetAdUnitId;
            FallbackAdUnitId = fallbackAdUnitId;
        }
    }
}
