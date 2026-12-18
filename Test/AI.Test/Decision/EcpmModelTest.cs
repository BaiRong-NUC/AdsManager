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
        /// <summary>核对价格变化量、直接价格与对数还原, 并用原 CatBoost 的结果验证实际模型.</summary>
        internal static void Prices()
        {
            // 末价为 10, 下跌 3 后应得到 7. 负变化量不能在加回末价之前截断.
            TestAssert.That(EcpmPredictor.Restore("delta", -3, 10).Equals(7d) &&
                EcpmPredictor.Restore("delta", -11, 10).Equals(0d) &&
                EcpmPredictor.Restore("direct", 7, 10).Equals(7d) &&
                Math.Abs(EcpmPredictor.Restore("log", Math.Log(8), 10).GetValueOrDefault() - 7) < 1e-12,
                "目标还原或零价截断顺序错误.");
            TestAssert.That(EcpmPredictor.Restore("log", 1000, 1) == null &&
                EcpmPredictor.Restore("delta", double.MaxValue, double.MaxValue) == null &&
                EcpmPredictor.Restore("direct", double.NegativeInfinity, 1) == null &&
                EcpmPredictor.Restore("delta", double.NaN, 1) == null, "无效输出被当作正常价格.");

            // 两种格式使用相同的已结算历史. 预期值由 Python 对 ecpm-v1 的 model.cbm 直接预测得到.
            var predictor = new EcpmPredictor(EcpmModelReader.Read(EcpmModelAsset.Read()));
            var context = new AdModelContext { Country = "US" };
            foreach (var format in new[] { AdFormat.INTER, AdFormat.REWARDED })
            {
                var history = new AdStatisticsSnapshot { Format = format, Paid = 1, Prices = [new(1, 8)] };
                var price = predictor.Predict(new AdTierModelInput(format, context, history));
                TestAssert.That(Math.Abs(price.GetValueOrDefault() - 6.660171297990292) < 1e-8,
                    $"首笔历史的价格与 CatBoost 不符, format={format}.");
            }
        }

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
