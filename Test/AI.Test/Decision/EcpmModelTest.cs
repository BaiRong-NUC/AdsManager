using System;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    /// <summary>使用可手算的模型核对 SDK 与训练侧的推理约定.</summary>
    internal static class EcpmModelTest
    {
        /// <summary>一起覆盖类别条件、两种缺失分支、精确阈值和多棵树的最终缩放.</summary>
        internal static void Score()
        {
            // 第一棵树将三个判断结果直接编码为叶值. 第二棵为常量树, 第三棵单独检查缺失走左.
            var model = new EcpmModel("test", "direct", ["ad_format", "ecpm_lag_1", "country"], 2, -1,
            [
                new EcpmModel.Tree([
                    new EcpmModel.Split(2, 0, false, "US"),
                    new EcpmModel.Split(1, 7, true, null),
                    new EcpmModel.Split(0, 0, false, "REWARDED")
                ], [0, 1, 2, 3, 4, 5, 6, 7]),
                new EcpmModel.Tree([], [0.5]),
                new EcpmModel.Tree([new EcpmModel.Split(1, 0, false, null)], [0, 10])
            ]);

            // 同一模型依次读取不同地区和格式, 验证输入独立且类别需要完全一致.
            TestAssert.That(model.Score([0, 7, 0], "US", "INTER").Equals(22d), "等于数值阈值时右移或最低位错误.");
            TestAssert.That(model.Score([0, 8, 0], "JP", "REWARDED").Equals(32d), "多层分裂位序或缩放错误.");
            TestAssert.That(model.Score([0, float.NaN, 0], "US", "REWARDED").Equals(14d), "缺失方向错误.");
            TestAssert.That(model.Score([0, 0, 0], "UNKNOWN", "INTER").Equals(0d), "零价被当作缺失.");
            TestAssert.Throws<ArgumentException>(() => model.Score([], "US", "INTER"), "输入不完整时仍执行推理.");
        }
    }
}
