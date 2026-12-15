using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Samples
{
    /// <summary>宿主按采集时刻提供的非身份信息, 未获授权或不可获取的字段留空.</summary>
    public struct AdEnvironment
    {
        public string AppVersion { get; set; } // 应用版本.
        public string Platform { get; set; } // 运行平台.
        public string Country { get; set; } // 当时可用的国家或地区.
        public string DeviceBrand { get; set; } // 设备品牌.
        public string DeviceModel { get; set; } // 设备型号.
        public string OsVersion { get; set; } // 操作系统版本.
        public string Language { get; set; } // 系统语言代码.
        public string DevicePerformance { get; set; } // 性能分级.
        public string NetworkType { get; set; } // 网络连接类型.
        public int? InstallDays { get; set; } // 安装天数.
        public string PlayerSegment { get; set; } // 业务已判定的分层, 不填玩家 ID.
        public string StrategyVersion { get; set; } // 策略版本.
        public string ModelVersion { get; set; } // 实际使用的模型版本.
        public string ConfigVersion { get; set; } // 生效的单元与底价配置版本.
        public string ExperimentGroup { get; set; } // 实验分组.
        public bool? IsTest { get; set; } // 是否为测试流量.
    }

    /// <summary>宿主只提供当前已知信息, 统计指标由真实历史事件计算.</summary>
    public sealed class AdSampleSource
    {
        public Func<AdEnvironment> Environment { get; set; } // 获取当前设备、配置及玩家分层.
        public Func<AdPlayerSnapshot?> Player { get; set; } // 游戏提供的当前统计, 未授权时返回空.
        public Func<AdFormat, string, double?> FloorUsd { get; set; } // 单元有效千次展示美元底价, 未知为空.

        /// <summary>独立读取两组输入, 任一来源失败时保留另一组.</summary>
        /// <param name="format">当前广告格式.</param>
        /// <param name="sample">本轮快照.</param>
        internal void Read(AdFormat format, ref AdTrainingSample sample)
        {
            try
            {
                sample.Environment = Environment?.Invoke() ?? default;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取环境失败, format={format}, 环境留空. {exception}");
            }

            // 玩家字段单独校验, 未授权时不复用旧数据.
            try
            {
                sample.Player = Player?.Invoke()?.Normalize();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取游戏统计失败, format={format}, 玩家快照留空. {exception}");
            }
        }
    }

    /// <summary>候选档位只表示当时可选, 不代表真实发单.</summary>
    public struct AdCandidate
    {
        public int Tier { get; set; } // 从 1 开始的档位.
        public string AdUnitId { get; set; } // 单元映射.
        public double? FloorUsd { get; set; } // 有效美元底价, 区分零和未知.
        public string State { get; set; } // 采集时的库存状态.
        public bool IsRetrying { get; set; } // 是否正在等待退避到期.
        public long? CacheAgeMs { get; set; } // 就绪库存年龄.
        public string LoadId { get; set; } // 在途或可用库存来源.
    }

    /// <summary>决策、真实加载和业务机会发生前的快照. 数组按值复制以隔离接收器.</summary>
    public struct AdTrainingSample
    {
        private AdCandidate[] _candidates; // 按配置顺序冻结所有档位.
        public long CapturedUtcMs { get; set; } // 生成输入的 UTC 毫秒.
        public long ThroughSequence { get; set; } // 同一运行中允许参与历史统计的最大事件序号.
        public int LocalHour { get; set; } // 当地小时.
        public int DayOfWeek { get; set; } // 当地星期, 周日为 0.
        public int OffsetMinutes { get; set; } // 当地时区偏移分钟.
        public long SessionDurationMs { get; set; } // 管理器运行时间.
        public AdEnvironment Environment { get; set; } // 宿主输入副本.
        public AdPlayerSnapshot? Player { get; set; } // 生成输入时的游戏数据副本.
        public int? PreviousTier { get; set; } // 模型输入中的上次目标.
        public bool? PreviousAvailable { get; set; } // 实际送入模型的上次可用结果.
        public int? PreviousActualTier { get; set; } // 输入历史中的上次实际展示档位.
        public bool? AssumedAvailable { get; set; } // 预推假设, 首次推理为空.
        public double? LastEcpm { get; set; } // 模型实际可见的最近收益.
        public string SelectionReason { get; set; } // 规则、模型或异常回退.
        public AdCandidate[] Candidates
        {
            get => (AdCandidate[])this._candidates?.Clone();
            set => this._candidates = (AdCandidate[])value?.Clone();
        }
    }
}
