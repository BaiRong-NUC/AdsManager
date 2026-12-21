namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>保存模型与退档回放的固定 Android 样本, 与 Ant 的宿主配置独立核对.</summary>
    internal static class AntInterstitialFixture
    {
        /// <summary>将首测样本装入指定模拟配置, 只覆盖插屏参数.</summary>
        /// <param name="config">使用离线平台的本次回放配置.</param>
        internal static void ApplyAndroidInterstitial(this AdsConfig config)
        {
            // 首项是常备基准, 后续按游戏提供的美国插屏实际底价档位顺序排列.
            config.InterstitialIds = new[]
            {
                "f5633c43d560e0a1", // Base
                "8af4fad53a5d63fe", // P5
                "7d4c0e226ab22057", // P15
                "e7ef9ee357d83f95", // P25
                "5e2bfe75130b1475", // P35
                "303df191f34a2553", // P45
                "c21489db7f392951", // P55
                "660c1cc8d2d9a645", // P65
                "0248c23b8ca058a0", // P75
                "10b2abd16297830a", // P85
                "bf13322aad42e7a4"  // P95
            };

            // Sheet1 B8:J10 给出 P10 至 P90 的查档分界. 例如 [6.856, 10.1298) 选择 P15.
            config.InterstitialBoundaries = new[]
            {
                6.856, 10.1298, 13.1969, 16.8942, 22.8908, 30.8466, 43.9469, 72.206, 125.323
            };

            // 只授权本次核对的这套单元. 运行中的真实地区仍由每轮的 ModelContext 提供.
            config.InterstitialProbe.ConfirmAscendingFloors = country => country == "US";
            config.InterstitialProbe.Enabled = true;
        }
    }
}
