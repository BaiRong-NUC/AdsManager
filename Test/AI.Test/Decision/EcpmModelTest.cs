using System;
using System.IO;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    /// <summary>使用可手算的模型核对 SDK 与训练侧的推理约定.</summary>
    internal static class EcpmModelTest
    {
        /// <summary>调整文件列序, 逐项验证两个类别与七项同格式历史正确投影.</summary>
        internal static void Projection()
        {
            // 人为打乱列序. 各分裂的阈值选在相邻字段值之间, 通过位序识别位置错误.
            string[] names = ["ecpm_std_10", "ecpm_mean_10", "country", "history_ad_count", "ecpm_lag_3",
                "ecpm_lag_2", "ad_format", "ecpm_mean_3", "ecpm_lag_1"];
            EcpmModel.Split[] conditions = [
                new(0, 3, false, null), new(1, 5, false, null), new(2, 0, false, "US"),
                new(3, 9, false, null), new(4, 1, false, null), new(5, 4, false, null),
                new(6, 0, false, "REWARDED"), new(7, 6, false, null), new(8, 9, false, null)
            ];
            var values = new double[512];
            for (var index = 0; index < values.Length; index++)
                values[index] = index;
            var model = new EcpmModel("test", "delta", names, 1, 0, [new EcpmModel.Tree(conditions, values)]);
            var predictor = new EcpmPredictor(model);

            // 插屏历史为 10、6、2、0. 均价分别为 6 与 4.5, 标准差约 3.84, 累计 12 笔.
            var history = new AdStatisticsSnapshot { Format = AdFormat.INTER, Paid = 12,
                Prices = [new(12, 10), new(11, 6), new(10, 2), new(9, 0)] };
            var context = new AdModelContext { Country = "美国" };
            context.Normalize();
            var inter = new AdTierModelInput(history.Format, context, history);
            var rewarded = new AdTierModelInput(AdFormat.REWARDED, default, null);
            TestAssert.That(predictor.Score(inter).Equals(317d) && predictor.Score(rewarded).Equals(64d) &&
                predictor.Score(inter).Equals(317d), "地区、格式或历史投影错位, 或双格式间复用了输入.");

            // 异常模型应在导入时拒绝, 防止把类别字段解释为连续数值.
            var wrong = new EcpmModel("test", "direct", ["country", "ad_format", "ecpm_lag_1"], 1, 0,
                [new EcpmModel.Tree([new EcpmModel.Split(0, 1, false, null)], [0, 1])]);
            TestAssert.Throws<InvalidDataException>(() => _ = new EcpmPredictor(wrong), "地区被当作数值使用.");
            TestAssert.Throws<InvalidDataException>(() => _ = new EcpmPredictor(new EcpmModel("test", "direct",
                ["country", "ad_format", "ecpm_lag_1", "target_ecpm"], 1, 0, [])), "训练标签进入了推理输入.");
        }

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
