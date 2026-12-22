using System;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Test.Simulated
{
    /// <summary>仅记录视图操作的离线平台, 测试可主动控制加载、刷新和收入时序.</summary>
    internal sealed class SimulatedBannerPlatform : IBannerPlatform, IBannerFailureInfo
    {
        public event Action Loaded;
        public event Action LoadFailed;
        public event Action<double, string> RevenuePaid;

        public bool IsNetworkFailure { get; private set; } // 当前失败回调是否模拟网络故障.
        internal bool AutoLoad { get; set; } = true; // 默认公开入口在创建时即返回首载成功.
        internal bool FailCreation { get; set; } // 模拟厂商创建过程中抛错.
        internal bool FailShow { get; set; } // 模拟原生视图已打开但启动刷新失败.
        internal BannerConfig Config { get; private set; } // 实际交给平台的配置.
        internal int Creates { get; private set; } // 创建次数.
        internal int Loads { get; private set; } // 包含创建时首载的请求次数.
        internal int Shows { get; private set; } // 展示次数.
        internal int Hides { get; private set; } // 隐藏次数.
        internal int Disposals { get; private set; } // 释放次数.
        internal bool Refreshing { get; private set; } // 自动刷新当前是否开启.

        /// <summary>创建初始隐藏视图并发起首载, 支持同步抛错.</summary>
        /// <param name="config">启动时冻结的配置.</param>
        public void Create(BannerConfig config)
        {
            Creates++;
            Config = config;
            if (FailCreation)
                throw new InvalidOperationException("模拟 Banner 创建失败.");
            Load();
        }

        /// <summary>记录一次请求, 同步或由用例手工完成.</summary>
        public void Load()
        {
            Loads++;
            if (AutoLoad)
                Complete();
        }

        /// <summary>显示后根据配置启用自动刷新.</summary>
        public void Show()
        {
            Shows++;
            if (FailShow)
                throw new InvalidOperationException("模拟 Banner 展示失败.");
            Refreshing = Config.AutoRefreshOnShow;
        }

        /// <summary>模拟停止刷新并隐藏.</summary>
        public void Hide()
        {
            Hides++;
            Refreshing = false;
        }

        /// <summary>返回成功加载, 也用于模拟自动刷新后的新素材.</summary>
        internal void Complete()
        {
            IsNetworkFailure = false;
            Loaded?.Invoke();
        }

        /// <summary>模拟首次请求或自动刷新失败.</summary>
        /// <param name="network">为真时模拟网络错误, 默认为普通失败.</param>
        internal void Fail(bool network = false)
        {
            // 先提供本次失败的分类, 流程收到通知时即可决定是否安排重试.
            IsNetworkFailure = network;
            LoadFailed?.Invoke();
        }

        /// <summary>模拟一次 Banner 收益通知.</summary>
        /// <param name="usd">本次回调的美元金额.</param>
        internal void Pay(double usd) => RevenuePaid?.Invoke(usd, "Test");

        /// <summary>记录销毁视图的次数.</summary>
        public void Dispose()
        {
            Disposals++;
            Refreshing = false;
        }
    }
}
