#if UNITY_5_3_OR_NEWER
using System;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Utils.Logging;
using UnityEngine;

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>将单个 Banner 的原生操作与静态回调限制在当前运行期和单元内.</summary>
    public sealed class MaxBannerPlatform : IBannerPlatform, IBannerFailureInfo
    {
        private string _unit; // 仅订阅当前 Banner 单元, 释放时先置空.
        private bool _autoRefresh; // 当前显示期间是否允许自动刷新.
        private bool _networkFailure; // 只在当前单元明确报告网络错误时允许流程安排重试.

        bool IBannerFailureInfo.IsNetworkFailure => this._networkFailure;

        public event Action Loaded;
        public event Action LoadFailed;
        public event Action<double, string> RevenuePaid;

        /// <summary>订阅后再创建. MAX 的 CreateBanner 已发起首轮请求, 此处只配置外观并保持隐藏.</summary>
        /// <param name="config">宿主配置的冻结副本.</param>
        public void Create(BannerConfig config)
        {
            if (this._unit != null)
                throw new InvalidOperationException("当前运行已创建 Banner.");

            // 先订阅回调, 即便模拟器同步返回结果也能记下本次加载.
            this._unit = config.AdUnitId;
            this._autoRefresh = config.AutoRefreshOnShow;
            MaxSdkCallbacks.Banner.OnAdLoadedEvent += OnLoaded;
            MaxSdkCallbacks.Banner.OnAdLoadFailedEvent += OnLoadFailed;
            MaxSdkCallbacks.Banner.OnAdRevenuePaidEvent += OnRevenue;

            // MAX 9.7.1 使用 AdViewConfiguration. 高度为游戏布局值, MAX 只接受宽度和背景色.
            var position = Enum.Parse<MaxSdkBase.AdViewPosition>(config.Position.ToString());
            MaxSdk.CreateBanner(this._unit, new MaxSdkBase.AdViewConfiguration(position));
            Hide();
            MaxSdk.SetBannerWidth(this._unit, config.Width);
            var color = config.BackgroundColor;
            MaxSdk.SetBannerBackgroundColor(this._unit, new Color(color.Red, color.Green, color.Blue, color.Alpha));
            MaxSdk.SetBannerPlacement(this._unit, config.Placement ?? string.Empty);
        }

        /// <summary>在停止自动刷新期间手工重试加载.</summary>
        public void Load() => MaxSdk.LoadBanner(this._unit);

        /// <summary>展示已加载广告, 仅在允许时启动自动刷新.</summary>
        public void Show()
        {
            MaxSdk.ShowBanner(this._unit);
            if (this._autoRefresh)
                MaxSdk.StartBannerAutoRefresh(this._unit);
        }

        /// <summary>停止定时刷新. 即便平台停止刷新异常也要继续请求隐藏.</summary>
        public void Hide()
        {
            try
            {
                MaxSdk.StopBannerAutoRefresh(this._unit);
            }
            finally
            {
                MaxSdk.HideBanner(this._unit);
            }
        }

        /// <summary>仅转交本次创建的 Banner 回调, 解除订阅后忽略旧委托.</summary>
        /// <param name="id">事件携带的广告单元.</param>
        /// <param name="info">平台的附加单元信息.</param>
        /// <returns>回调与本次单元相符时为真.</returns>
        private bool Matches(string id, MaxSdkBase.AdInfo info) => this._unit != null && this._unit == id &&
            (string.IsNullOrEmpty(info?.AdUnitIdentifier) || info.AdUnitIdentifier == id);

        /// <summary>交付首次加载或原生自动刷新成功.</summary>
        /// <param name="id">回调的单元 ID.</param>
        /// <param name="info">加载结果.</param>
        private void OnLoaded(string id, MaxSdkBase.AdInfo info)
        {
            if (!Matches(id, info))
                return;

            // 初次或刷新成功均可结束上一次网络故障, 实际是否展示由流程复核游戏意图.
            this._networkFailure = false;
            AdsLog.Info($"MAX Banner 加载成功, id={id}.");
            Loaded?.Invoke();
        }

        /// <summary>只记录本单元的错误码、耗时和固定的网络分类, 供流程判断能否自动重试.</summary>
        /// <param name="id">加载单元.</param>
        /// <param name="error">平台错误码来源.</param>
        private void OnLoadFailed(string id, MaxSdkBase.ErrorInfo error)
        {
            if (!Matches(id, null))
                return;

            // 原始消息可能带有地址或凭据. 将域名解析失败提炼为固定标记, 其余原因沿用 MAX 错误码.
            this._networkFailure = error?.Code is MaxSdkBase.ErrorCode.NetworkError
                or MaxSdkBase.ErrorCode.NetworkTimeout or MaxSdkBase.ErrorCode.NoNetwork;
            var dns = this._networkFailure &&
                error?.Message?.IndexOf("Unable to resolve host", StringComparison.OrdinalIgnoreCase) >= 0;
            var reason = dns ? ", reason=DNS" : string.Empty;
            AdsLog.Warn($"MAX Banner 加载失败, id={id}, code={error?.Code}{reason}, latencyMs={error?.LatencyMillis}.");
            LoadFailed?.Invoke();
        }

        /// <summary>转交收入标量, 不把厂商响应带入业务模块.</summary>
        /// <param name="id">展示单元.</param>
        /// <param name="info">含收入和渠道的 MAX 回调.</param>
        private void OnRevenue(string id, MaxSdkBase.AdInfo info)
        {
            if (info != null && Matches(id, info))
                RevenuePaid?.Invoke(info.Revenue, info.NetworkName);
        }

        /// <summary>先隔离迟到事件, 再销毁原生广告视图.</summary>
        public void Dispose()
        {
            var id = this._unit;
            if (id == null)
                return;
            this._unit = null;
            MaxSdkCallbacks.Banner.OnAdLoadedEvent -= OnLoaded;
            MaxSdkCallbacks.Banner.OnAdLoadFailedEvent -= OnLoadFailed;
            MaxSdkCallbacks.Banner.OnAdRevenuePaidEvent -= OnRevenue;
            MaxSdk.DestroyBanner(id);
        }
    }
}
#endif
