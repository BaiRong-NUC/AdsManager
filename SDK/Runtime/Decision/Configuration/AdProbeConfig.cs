using System;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Decision.Configuration
{
    /// <summary>单一格式的上探授权, 单元和价格分界复用该格式的 AdUnitConfig.</summary>
    public sealed class AdProbeConfig
    {
        public bool Enabled { get; set; } // 游戏在实验版本中按格式开启, 默认关闭.
        public Func<string, bool> ConfirmAscendingFloors { get; set; } // 接收本轮国家代码, 仅当该地区参与且梯度实际底价严格递增时返回 true.

        /// <summary>用已经规范化的地区核对当前格式的实际底价顺序和实验范围.</summary>
        /// <param name="format">需要核对的格式, 用于故障定位.</param>
        /// <param name="country">本轮唯一一次读取的地区代码.</param>
        /// <returns>游戏明确允许使用这套梯度时为真.</returns>
        internal bool Allows(AdFormat format, string country)
        {
            // 未知地区和缺少确认信息时保留原有选档路径.
            if (!Enabled || country == "UNKNOWN" || ConfirmAscendingFloors == null)
                return false;

            // 游戏可能在运行中关闭实验. 核对失败只影响当前格式的上探资格.
            try
            {
                return ConfirmAscendingFloors(country) && Enabled;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"上探底价确认异常, format={format}, country={country}, 使用常规选档. {exception}");
                return false;
            }
        }
    }
}
