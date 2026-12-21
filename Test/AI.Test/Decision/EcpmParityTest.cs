using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text.Json;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    /// <summary>用训练端同批导出的匿名输入核对价格和档位, 独立测量模型开销.</summary>
    internal static class EcpmParityTest
    {
        /// <summary>读取交付包中的对照输入, 用实际 SDK 模型和美国插屏价格分界逐条复算.</summary>
        internal static void Examples()
        {
            var config = new AdsConfig();
            config.ApplyAndroidInterstitial();
            var flow = config.BuildFlowConfig();
            var model = config.ResolveModel(flow, EcpmModelAsset.Read);
            using var resource = typeof(EcpmParityTest).Assembly.GetManifestResourceStream("EcpmExamples.json");
            using var file = JsonDocument.Parse(resource ?? throw new FileNotFoundException("缺少 Python 对照样本."));
            var examples = file.RootElement.GetProperty("predictions");
            TestAssert.That(examples.GetArrayLength() > 0, "对照表缺少预测样本.");

            // 样本按真实字段名称读取, 预期值来自原 CatBoost 模型. 超出价格容差或跨档均视为失败.
            var serializer = new DataContractJsonSerializer(typeof(AdTierModelInput));
            var maxError = 0d;
            var position = 0;
            foreach (var row in examples.EnumerateArray())
            {
                var input = ReadInput(serializer, row);
                var price = model(input).GetAwaiter().GetResult();
                var expected = row.GetProperty("expected_ecpm").GetDouble();
                var tier = row.GetProperty("expected_tier").GetInt32();
                var error = Math.Abs(price.GetValueOrDefault(double.NaN) - expected);
                TestAssert.That(error <= 1e-8 && (int)flow.Interstitial.TierFor(price.GetValueOrDefault()) == tier,
                    $"样本 {position} 价格或档位不一致, expected={expected:R}, actual={price:R}, tier={tier}.");
                maxError = Math.Max(maxError, error);
                position++;
            }

            // 对照表另含所有等值边界. 价格分界属于格式的单元表, 模型只返回美元价格.
            var prices = file.RootElement.GetProperty("prices");
            var tiers = file.RootElement.GetProperty("tiers");
            // 交付样本的开头是 0 和 7 两个对照价, 余下各项要与宿主回放的分界逐项一致.
            var boundaries = prices.EnumerateArray().Skip(2).Select(value => value.GetDouble());
            TestAssert.That(config.InterstitialBoundaries.SequenceEqual(boundaries), "插屏回放与训练导出的价格分界不一致.");
            TestAssert.That(prices.GetArrayLength() == tiers.GetArrayLength(), "交付样本价格与预期档位数量不匹配.");

            // 再核对 SDK 实际查档, 避免数值匹配但等值分界的方向发生变化.
            for (var index = 0; index < prices.GetArrayLength(); index++)
                TestAssert.That((int)flow.Interstitial.TierFor(prices[index].GetDouble()) == tiers[index].GetInt32(),
                    $"与 Python 对照表的第 {index} 个边界不一致.");
            AdsLog.Info($"eCPM 交付样本核对, rows={position}, max_error={maxError:R}.");
        }

        /// <summary>按 SDK 数据契约反读已计算的历史特征, 避免由三笔价格推测十笔窗口.</summary>
        /// <param name="serializer">SDK 只读输入的本地反序列化器.</param>
        /// <param name="row">导出器提供的单行匿名样本.</param>
        /// <returns>模型调用时使用的冻结输入.</returns>
        private static AdTierModelInput ReadInput(DataContractJsonSerializer serializer, JsonElement row)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Country = row.GetProperty("country"),
                Format = Enum.Parse<AdFormat>(row.GetProperty("ad_format").GetString() ??
                    throw new InvalidDataException("对照样本缺少广告格式.")),
                LastEcpm = row.GetProperty("ecpm_lag_1"),
                SecondEcpm = row.GetProperty("ecpm_lag_2"),
                ThirdEcpm = row.GetProperty("ecpm_lag_3"),
                MeanLast3Ecpm = row.GetProperty("ecpm_mean_3"),
                MeanLast10Ecpm = row.GetProperty("ecpm_mean_10"),
                StdLast10Ecpm = row.GetProperty("ecpm_std_10"),
                HistoryAdCount = row.GetProperty("history_ad_count")
            });
            using var buffer = new MemoryStream(bytes, false);
            return (AdTierModelInput)serializer.ReadObject(buffer);
        }

        /// <summary>计量预热后的模型解析和推理, 按调用线程记录托管分配, 不用机器相关的时间作通过条件.</summary>
        internal static void Measure()
        {
            // 先准备两份固定输入, 把统计读取和构造快照的成本排除在树推理计时之外.
            var context = new AdModelContext { Country = "US" };
            var history = new AdStatisticsSnapshot { Format = AdFormat.INTER, Paid = 1, Prices = [new(1, 8)] };
            var inter = new AdTierModelInput(history.Format, context, history);
            var rewarded = new AdTierModelInput(AdFormat.REWARDED, context, new AdStatisticsSnapshot
            {
                Format = AdFormat.REWARDED, Paid = 3, Prices = [new(3, 5.6), new(2, 6.5), new(1, 8)]
            });

            // 量取一次读取、解压、解析和绑定的累计分配, 含临时缓冲区.
            var timer = new Stopwatch();
            var before = GC.GetAllocatedBytesForCurrentThread();
            timer.Start();
            var predictor = new EcpmPredictor(EcpmModelReader.Read(EcpmModelAsset.Read()));
            timer.Stop();
            var startupBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var startupMs = timer.Elapsed.TotalMilliseconds;

            // 交替输入两种格式, 比较纯推理与实际委托入口, 单独列出 Task 返回包装的分配.
            var config = new AdsConfig(["base", "low"]);
            var model = config.ResolveModel(config.BuildFlowConfig(), EcpmModelAsset.Read);
            for (var index = 0; index < 1000; index++)
                _ = model(inter).GetAwaiter().GetResult();
            const int iterations = 10000;
            before = GC.GetAllocatedBytesForCurrentThread();
            timer.Restart();
            var total = 0d;
            for (var index = 0; index < iterations; index++)
                total += predictor.Predict((index & 1) == 0 ? inter : rewarded).GetValueOrDefault();
            timer.Stop();
            var coreBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var coreUs = timer.Elapsed.TotalMicroseconds / iterations;

            before = GC.GetAllocatedBytesForCurrentThread();
            timer.Restart();
            var wrapped = 0d;
            for (var index = 0; index < iterations; index++)
                wrapped += model((index & 1) == 0 ? inter : rewarded).GetAwaiter().GetResult().GetValueOrDefault();
            timer.Stop();
            var wrapperBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            TestAssert.That(total > 0 && total.Equals(wrapped), "实际委托与模型输出不一致.");
            AdsLog.Info($"eCPM 性能, init_ms={startupMs:F3}, init_bytes={startupBytes}, n={iterations}, " +
                $"core_us={coreUs:F3}, core_bytes={coreBytes / iterations}, delegate_us={timer.Elapsed.TotalMicroseconds / iterations:F3}, " +
                $"delegate_bytes={wrapperBytes / iterations}.");
        }
    }
}
