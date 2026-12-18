using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace LSFramework.Ads.Decision.Model
{
    /// <summary>读取训练端导出的 ECPM v1 小端文件. 校验完成前不向调用方交付模型.</summary>
    internal static class EcpmModelReader
    {
        private const int MaxPayload = 16 * 1024 * 1024; // 限制移动端一次解压的内存, 防止损坏的长度触发巨额分配.
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true); // 无效类别文本必须拒绝, 避免悄悄更改分支.

        /// <summary>读取完整模型, 文件损坏或版本不支持时抛出数据异常供初始化入口处理.</summary>
        /// <param name="bytes">导出的 GZip 二进制内容.</param>
        /// <returns>已验证的模型参数.</returns>
        internal static EcpmModel Read(byte[] bytes)
        {
            // 先校验文件头. BinaryReader 使用小端编码, 0x4D504345 对应 ECPM.
            using var source = new MemoryStream(Decompress(bytes), false);
            using var reader = new BinaryReader(source, Utf8);
            if (reader.ReadUInt32() != 0x4D504345 || reader.ReadByte() != 1)
                throw new InvalidDataException("eCPM 模型标识或格式版本不受支持.");
            var count = reader.ReadByte();
            var treeCount = reader.ReadUInt32();
            var scale = ReadFinite(reader);
            var bias = ReadFinite(reader);
            var version = ReadText(reader);
            var target = ReadText(reader);
            if (count == 0 || treeCount == 0 || target != "delta" && target != "log" && target != "direct")
                throw new InvalidDataException("模型目标、特征数或树数无效.");

            // 输入顺序来自文件, 重名会使同一特征出现多个下标.
            var features = new string[count];
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < count; index++)
            {
                features[index] = ReadText(reader);
                if (!names.Add(features[index]))
                    throw new InvalidDataException("模型特征名称重复.");
            }

            // 一棵零深度树也至少包含深度和一个双精度叶值. 分配前检查剩余空间.
            if (treeCount > (source.Length - source.Position) / (1 + sizeof(double)))
                throw new InvalidDataException("模型树数量超过剩余文件长度.");
            var trees = new EcpmModel.Tree[treeCount];
            for (var index = 0; index < trees.Length; index++)
                trees[index] = ReadTree(reader, count);
            if (source.Position != source.Length)
                throw new InvalidDataException("模型尾部存在多余数据.");
            return new EcpmModel(version, target, features, scale, bias, trees);
        }

        /// <summary>按 GZip 尾部声明的原文长度分配一次缓冲, 完整消费压缩流以触发校验.</summary>
        /// <param name="bytes">磁盘资源的原始字节.</param>
        /// <returns>长度与解压结果相符的原文.</returns>
        private static byte[] Decompress(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 18 || bytes[0] != 0x1f || bytes[1] != 0x8b)
                throw new InvalidDataException("模型缺失或 GZip 文件头损坏.");
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4));
            if (size == 0 || size > MaxPayload)
                throw new InvalidDataException("模型解压长度异常.");

            // 单次 Read 可能只返回一部分数据. 必须循环到目标长度并确认流已结束.
            using var source = new MemoryStream(bytes, false);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            var result = new byte[size];
            var offset = 0;
            while (offset < result.Length)
            {
                var read = gzip.Read(result, offset, result.Length - offset);
                if (read == 0)
                    throw new InvalidDataException("模型压缩内容被截断.");
                offset += read;
            }
            if (gzip.ReadByte() != -1)
                throw new InvalidDataException("模型解压长度不一致.");
            return result;
        }

        /// <summary>按导出的位序读取树的条件和叶值.</summary>
        /// <param name="reader">定位到当前树的读取器.</param>
        /// <param name="count">可用特征数量.</param>
        /// <returns>一棵完整对称树.</returns>
        private static EcpmModel.Tree ReadTree(BinaryReader reader, int count)
        {
            var depth = reader.ReadByte();
            if (depth > 16)
                throw new InvalidDataException("分裂深度超过 CatBoost 对称树上限.");
            var splits = new EcpmModel.Split[depth];
            for (var level = 0; level < depth; level++)
            {
                // 类型 0 和 1 分别表示数值缺失走左、右支. 类型 2 携带类别文本.
                var index = reader.ReadByte();
                var kind = reader.ReadByte();
                if (index >= count || kind > 2)
                    throw new InvalidDataException("分裂特征下标或条件类型无效.");
                if (kind == 2)
                {
                    splits[level] = new EcpmModel.Split(index, 0, false, ReadText(reader));
                    continue;
                }
                var border = reader.ReadSingle();
                if (float.IsNaN(border) || float.IsInfinity(border))
                    throw new InvalidDataException("分裂阈值无效.");
                splits[level] = new EcpmModel.Split(index, border, kind == 1, null);
            }

            // 常量树有一个叶子, 其余树的叶数随深度翻倍.
            var leaves = new double[1 << depth];
            for (var leaf = 0; leaf < leaves.Length; leaf++)
                leaves[leaf] = ReadFinite(reader);
            return new EcpmModel.Tree(splits, leaves);
        }

        /// <summary>读取长度前缀为单字节的 UTF-8 文本.</summary>
        /// <param name="reader">定位到长度字段的读取器.</param>
        /// <returns>非空的原始字符串.</returns>
        private static string ReadText(BinaryReader reader)
        {
            var size = reader.ReadByte();
            var buffer = reader.ReadBytes(size);
            if (size == 0 || buffer.Length != size)
                throw new InvalidDataException("模型字符串为空或被截断.");
            return Utf8.GetString(buffer);
        }

        /// <summary>拒绝可能污染所有预测的非有限参数.</summary>
        /// <param name="reader">定位到双精度值的读取器.</param>
        /// <returns>原始双精度参数.</returns>
        private static double ReadFinite(BinaryReader reader)
        {
            var value = reader.ReadDouble();
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new InvalidDataException("模型包含非有限参数.");
            return value;
        }
    }
}
