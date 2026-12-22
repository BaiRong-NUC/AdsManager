using System;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Tracking
{
    /// <summary>宿主分别控制本地统计、调试明细与广告出口, 远程服务就绪状态由 Lifecycle 管理.</summary>
    public sealed class AdTrackingOptions
    {
#if UNITY_5_3_OR_NEWER
        private bool? _localFiles; // 宿主显式设置的本地明细开关, 空值沿用运行环境默认值.
        private static bool DevelopmentBuild => UnityEngine.Application.isEditor || UnityEngine.Debug.isDebugBuild;

        // 观测包通过本次构建的独立编译符号默认开启本地记录. 正式投放判断仍使用实际构建类型.
        // 游戏显式设置始终优先, 包括在诊断构建中主动关闭本地记录.
        public bool LocalFiles
        {
#if ADS_MANAGER_LOCAL_FILES
            get => this._localFiles ?? true;
#else
            get => this._localFiles ?? DevelopmentBuild;
#endif
            set => this._localFiles = value;
        }
#else
        public bool LocalFiles { get; set; } // 离线模拟仅在用例显式开启时写入明细.
#endif
        public IAdEventSink Sink { get; set; } // 自定义接收器替换标准与补充收入出口, 接收 Banner 时同时实现 IBannerRevenueSink.
        public Action<AdEvent> OnShowEvent { get; set; } // 游戏订阅已确认的展示、点击、正常关闭与已归属收益, 用于独立的业务统计.
        public string PolicyVersion { get; set; } // 业务提供的选档策略版本, 与单元配置和模型版本独立.
        public Func<bool> CanSend { get; set; } = () => true; // 游戏提供的发送条件, Firebase 与 Adjust 的就绪状态由各自出口另行检查.
        public bool LocalStatistics { get; set; } = true; // 默认恢复并更新本地推理历史.
        public IAdStatisticsStore StatisticsStore { get; set; } // 可选的宿主存储, 未指定时按格式写入 JSON.
        public Func<AdFormat, string, double?> FloorUsd { get; set; } // 本地核对的有效底价, 不参与选档.
        public string ConfigVersion { get; set; } // 当前单元配置版本.
        public string ModelVersion { get; set; } // 自定义预测函数的版本, 内置模型自动使用文件版本.
        public bool IsTest { get; set; } // 宿主指定的测试流量.
        internal Func<long> UtcNow { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // 统计与事件共用的 UTC 毫秒时钟.
#if UNITY_5_3_OR_NEWER
        internal bool TestTraffic => IsTest || DevelopmentBuild;
#else
        internal bool TestTraffic => true;
#endif
    }
}
