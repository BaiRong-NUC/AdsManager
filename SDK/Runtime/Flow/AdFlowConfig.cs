using LSFramework.Ads.Decision.Configuration;
using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow
{
    /// <summary>宿主启动时提供的广告单元配置, 供预加载和展示共用.</summary>
    public sealed class AdFlowConfig
    {
        public bool LowerOnLoadFailure { get; set; } = true; // 常规首档失败只退一档, 关闭时最多同档重试一次.
        public Func<AdModelContext> ModelContext { get; set; } // 推理前读取的宿主输入.
        public AdTrackingOptions Diagnostics { get; set; } // 决策快照使用的版本与底价.
        public IAdStatisticsReader Statistics { get; set; } // 选档前读取的本地统计, 可独立于远程上报启用.
        internal AdUnitConfig Rewarded { get; } // 激励的单元与分界配置.
        internal AdUnitConfig Interstitial { get; } // 插屏的单元与分界配置.
        internal string LocalModelVersion { get; set; } // 初始化时从内置模型读取的版本, 宿主自定义模型留空.
        internal bool WaitForFirstPreload { get; set; } // 托管入口等待 MAX, 直接构造流程的宿主仍可提前预测.

        /// <summary>至少启用一种格式时才需要启动广告 SDK.</summary>
        public bool HasEnabledFormats => Rewarded != null || Interstitial != null;

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="interstitialIds">插屏单元, 下标 0 为基准. 空数组或 null 停用.</param>
        /// <param name="rewardedBoundaries">激励价格分界, 基准不参与.</param>
        /// <param name="interstitialBoundaries">插屏价格分界, 基准不参与.</param>
        /// <param name="rewardedProbe">激励的独立上探配置, 省略时关闭.</param>
        /// <param name="interstitialProbe">插屏的独立上探配置, 省略时关闭.</param>
        public AdFlowConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null,
            AdProbeConfig rewardedProbe = null, AdProbeConfig interstitialProbe = null)
        {
            // 单独校验两个格式, 某个格式缺少 Base 时仍允许另一个格式及其他平台继续启动.
            Rewarded = BuildUnits(AdFormat.REWARDED, rewardedIds, rewardedBoundaries, rewardedProbe);
            Interstitial = BuildUnits(AdFormat.INTER, interstitialIds, interstitialBoundaries, interstitialProbe);
        }

        /// <summary>区分主动停用、缺少 Base 和可由选档层处理的梯度配置.</summary>
        /// <param name="format">待启用的广告格式.</param>
        /// <param name="ids">Base 在首位的单元表.</param>
        /// <param name="boundaries">同格式的梯度分界.</param>
        /// <param name="probe">同格式上探选项.</param>
        /// <returns>有效单元配置, 主动停用或缺少基准时为空.</returns>
        private static AdUnitConfig BuildUnits(AdFormat format, string[] ids, double[] boundaries, AdProbeConfig probe)
        {
            if (ids == null || ids.Length == 0)
                return null;
            if (string.IsNullOrWhiteSpace(ids[0]))
            {
                AdsLog.Warn($"广告基准单元为空, format={format}, 仅停用当前格式.");
                return null;
            }
            return new AdUnitConfig(format, ids, boundaries, probe);
        }
    }
}
