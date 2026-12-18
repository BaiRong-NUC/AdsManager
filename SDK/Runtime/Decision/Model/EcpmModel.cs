using System;

namespace LSFramework.Ads.Decision.Model
{
    /// <summary>一次解析形成的模型参数, 由两种广告格式共享, 不保存用户数据.</summary>
    internal sealed class EcpmModel
    {
        internal string Version { get; } // 训练运行编号, 与文件格式版本独立.
        internal string Target { get; } // 输出还原方式, 取 direct、log 或 delta.
        internal string[] Features { get; } // 分裂下标所引用的输入顺序.
        internal double Scale { get; } // 叶值总和的缩放倍数.
        internal double Bias { get; } // 缩放后加上的初始偏置.
        internal Tree[] Trees { get; } // 按训练顺序排列的对称树.
        private readonly int _countryIndex; // 地区的列位置, 其他类别列为广告格式.

        /// <summary>绑定已完成结构校验的模型.</summary>
        /// <param name="version">模型版本.</param>
        /// <param name="target">训练目标.</param>
        /// <param name="features">有序特征名称.</param>
        /// <param name="scale">输出缩放.</param>
        /// <param name="bias">输出偏置.</param>
        /// <param name="trees">包含分裂和叶值的树集合.</param>
        internal EcpmModel(string version, string target, string[] features, double scale, double bias, Tree[] trees)
        {
            Version = version;
            Target = target;
            Features = features;
            Scale = scale;
            Bias = bias;
            Trees = trees;
            this._countryIndex = Array.IndexOf(features, "country");
        }

        /// <summary>在调用方提供的特征上执行纯 C# 推理, 不保留本轮的输入或叶下标.</summary>
        /// <param name="numbers">按模型列序排列的单精度数值, 缺失为 NaN, 类别位置忽略.</param>
        /// <param name="country">规范化后的地区代码.</param>
        /// <param name="format">训练端使用的广告格式名.</param>
        /// <returns>所有树的双精度原始输出, 尚未按训练目标还原价格.</returns>
        internal double Score(ReadOnlySpan<float> numbers, string country, string format)
        {
            if (numbers.Length != Features.Length)
                throw new ArgumentException("模型输入长度与特征表不一致.", nameof(numbers));

            // 对称树的同一层共用一个分裂条件. 第一层对应最低位, 走右支才设置该位.
            var total = 0d;
            foreach (var tree in Trees)
            {
                var leaf = 0;
                for (var bit = 0; bit < tree.Splits.Length; bit++)
                {
                    ref readonly var split = ref tree.Splits[bit];
                    bool right;
                    if (split.Category != null)
                    {
                        var text = split.Index == this._countryIndex ? country : format;
                        right = string.Equals(text, split.Category, StringComparison.Ordinal);
                    }
                    else
                    {
                        // 等于阈值走左支. 数值零有实际含义, 只有 NaN 才使用导出的缺失方向.
                        var number = numbers[split.Index];
                        right = float.IsNaN(number) ? split.MissingRight : number > split.Border;
                    }
                    if (right)
                        leaf |= 1 << bit;
                }
                total += tree.Leaves[leaf];
            }

            // 按训练顺序累加完成后只缩放一次, 零深度树同样提供一个叶值.
            return total * Scale + Bias;
        }

        /// <summary>同一深度共享一条判断条件, 叶子按分裂结果组成的位序索引.</summary>
        internal readonly struct Tree
        {
            internal Split[] Splits { get; } // 从最低位开始的逐层条件.
            internal double[] Leaves { get; } // 保留训练端的双精度叶值.

            /// <summary>绑定一棵树的全部层和叶子.</summary>
            /// <param name="splits">按深度排列的条件.</param>
            /// <param name="leaves">与深度对应的完整叶值表.</param>
            internal Tree(Split[] splits, double[] leaves)
            {
                Splits = splits;
                Leaves = leaves;
            }
        }

        /// <summary>数值按单精度阈值分裂, 类别按原始文本相等分裂.</summary>
        internal readonly struct Split
        {
            internal int Index { get; } // 绑定到特征表的零基下标.
            internal float Border { get; } // 数值分界.
            internal bool MissingRight { get; } // 缺失数值是否进入右支.
            internal string Category { get; } // 类别等值条件, 数值分裂为空.

            /// <summary>固定单层分裂所需的参数.</summary>
            /// <param name="index">特征下标.</param>
            /// <param name="border">数值阈值.</param>
            /// <param name="missingRight">数值缺失方向.</param>
            /// <param name="category">类别匹配文本.</param>
            internal Split(int index, float border, bool missingRight, string category)
            {
                Index = index;
                Border = border;
                MissingRight = missingRight;
                Category = category;
            }
        }
    }
}
