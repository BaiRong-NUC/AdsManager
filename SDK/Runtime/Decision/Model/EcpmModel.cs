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
