using LSFramework.Ads.Contracts;
using LSFramework.Ads.Statistics;
using LSFramework.Ads.Statistics.Metrics;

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

        public AdStatisticsSnapshot Statistics { get; } // 推理开始时的同格式只读统计.
        public AdRevenueStatistics Baseline { get; } // 当前基准单元的收益窗口.
        public AdTier? PreviousActualTier { get; } // 上次实际展示档位.
        public double? SecondsSinceLast => Baseline == null || Statistics.CapturedUtcMs < Baseline.LastUtcMs
            ? (double?)null : (Statistics.CapturedUtcMs - Baseline.LastUtcMs) / 1000d; // 读取时距最近基准收益的秒数.

        /// <summary>当前基准单元最近一次有效 eCPM, 无样本时为空.</summary>
        public double? LastEcpm { get; }

        /// <summary>固定本次推理所需的格式、设备和历史信息.</summary>
        /// <param name="format">当前广告格式.</param>
        /// <param name="tierCount">该格式已配置的档位总数.</param>
        /// <param name="device">环境适配器提供的设备描述, 可为 null.</param>
        /// <param name="previousTarget">上一轮目标档位, 冷启动时为 null.</param>
        /// <param name="targetAvailable">上一轮目标的真实可用状态或当前分支的假设.</param>
        /// <param name="lastEcpm">当前基准单元最近一次有效 eCPM.</param>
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

        /// <summary>从同一时刻的决策状态和统计副本固定推理输入.</summary>
        /// <param name="format">模型所属格式.</param>
        /// <param name="tierCount">可用档数.</param>
        /// <param name="device">设备信息.</param>
        /// <param name="history">当前真实或假设的决策状态.</param>
        /// <param name="statistics">可选的同格式统计快照.</param>
        /// <param name="baseId">当前配置的基准单元.</param>
        internal AdTierModelInput(AdFormat format, int tierCount, string device, AdDecisionHistory history,
            AdStatisticsSnapshot statistics, string baseId)
            : this(format, tierCount, device, history.LastTarget > 0 ? (AdTier?)history.LastTarget : null,
                history.TargetAvailable, statistics?.Baseline(baseId)?.LastEcpm)
        {
            PreviousActualTier = history.LastDisplayedTier > 0 ? (AdTier?)history.LastDisplayedTier : null;
            Statistics = statistics;
            Baseline = statistics?.Baseline(baseId);
        }
    }
}
