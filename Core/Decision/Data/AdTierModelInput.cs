using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Decision.Data
{
    /// <summary>单次选档推理的只读输入, 可描述真实历史或预推分支.</summary>
    public sealed class AdTierModelInput
    {
        /// <summary>本次选档的广告格式, 例如激励或插屏.</summary>
        public AdFormat Format { get; }

        /// <summary>当前格式配置的档位总数, 包含基准档.</summary>
        public int TierCount { get; }

        /// <summary>运行环境提供的平台、操作系统和设备型号, 未提供时为 null.</summary>
        public string Device { get; }

        /// <summary>上一轮决策选定的目标档位, 首次选档且没有历史目标时为 null.</summary>
        public AdTier? PreviousTarget { get; }

        /// <summary>上一轮目标档是否可用. 预推成功分支时取 true, 失败分支时取 false. 没有历史目标时忽略此值.</summary>
        public bool TargetAvailable { get; }

        /// <summary>同格式最近一次收到收益回调的展示 eCPM, 等于该次美元收入乘以 1000. 尚无有效收益时为 null.</summary>
        public double? LastEcpm { get; }

        /// <summary>固定本次推理所需的格式、设备和历史信息.</summary>
        /// <param name="format">当前广告格式.</param>
        /// <param name="tierCount">该格式已配置的档位总数.</param>
        /// <param name="device">环境适配器提供的设备描述, 可为 null.</param>
        /// <param name="previousTarget">上一轮目标档位, 冷启动时为 null.</param>
        /// <param name="targetAvailable">上一轮目标的真实可用状态或当前分支的假设.</param>
        /// <param name="lastEcpm">同格式最近一次展示的 eCPM, 缺少收益回调时为 null.</param>
        public AdTierModelInput(
            AdFormat format,
            int tierCount,
            string device,
            AdTier? previousTarget,
            bool targetAvailable,
            double? lastEcpm)
        {
            Format = format;
            TierCount = tierCount;
            Device = device;
            PreviousTarget = previousTarget;
            TargetAvailable = targetAvailable;
            LastEcpm = lastEcpm;
        }
    }
}
