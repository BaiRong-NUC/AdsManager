using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Decision
{
    /// <summary>逐项核对交付包的身份、解析和损坏保护.</summary>
    internal static class EcpmModelReaderTest
    {
        /// <summary>从 SDK 实际资源读取训练端交付的模型并核对清单.</summary>
        internal static void Bundled()
        {
            var bytes = EcpmModelAsset.Read();
            var checksum = Convert.ToHexString(SHA256.HashData(bytes));
            TestAssert.That(checksum == "287ABAE8A28854598B857B39BA354458DB6DE998655A0880F0F2A6AE5F19C421",
                "内置文件与 ecpm-v1 训练交付清单的摘要不符.");

            // 必须读到最后一棵树, 同时核对类别、数值和缺失方向信息.
            var model = EcpmModelReader.Read(bytes);
            TestAssert.That(model.Version == "ecpm-v1" && model.Target == "delta" && model.Features.Length == 9 &&
                model.Trees.Length == 120 && model.Trees.Sum(tree => tree.Leaves.Length) == 7680, "模型头或树布局错误.");
            var first = model.Trees[0].Splits[0];
            TestAssert.That(first.Index == 2 && first.Border > 0.71638 && first.Border < 0.71639 && !first.MissingRight &&
                model.Trees.SelectMany(tree => tree.Splits).Any(split => split.Category == "US") &&
                model.Scale.Equals(1d) && model.Bias < 0, "条件、缩放或初始偏置解析错误.");
        }

        /// <summary>损坏的压缩流及结构完整但版本、长度错误的原文都应拒绝.</summary>
        internal static void Corrupted()
        {
            var bytes = EcpmModelAsset.Read();
            Reject(bytes[..^1]);
            var damaged = (byte[])bytes.Clone();
            damaged[^8] ^= 1;
            Reject(damaged);

            // 重新压缩变更后的原文, 确保验证到内部格式而非仅由 GZip 阻止.
            using var source = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            var payload = buffer.ToArray();
            foreach (var position in new[] { 0, 4, 9 })
            {
                var altered = (byte[])payload.Clone();
                altered[position] = 255;
                using var packed = new MemoryStream();
                using (var writer = new GZipStream(packed, CompressionMode.Compress, true))
                    writer.Write(altered);
                Reject(packed.ToArray());
            }
        }

        /// <summary>确认错误输入不会交付部分模型.</summary>
        /// <param name="bytes">模拟损坏的二进制资源.</param>
        private static void Reject(byte[] bytes)
        {
            TestAssert.Throws<InvalidDataException>(() => EcpmModelReader.Read(bytes), "损坏的模型被接受.");
        }
    }
}
