#if UNITY_5_3_OR_NEWER
using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Adapters.Ads.Unity.Max
{
    /// <summary>将 MAX 激励和插屏的加载结果交给库存, 将展示回调交给发起它的会话.</summary>
    public sealed class MaxFullScreenPlatform : IAdLoader, IAdPresenter, IDisposable
    {
        private AdFlow _flow;
        private Action _onReady;
        private AdShowSession _session;

        // MAX 用 MaxSdk 的平台相关基类提供同名静态 API, 须经 MaxSdk 调用才能随构建平台切换实现.
        // ReSharper disable AccessToStaticMemberViaDerivedType
        /// <summary>先绑定 MAX 事件, 再检查或启动 SDK 初始化.</summary>
        /// <param name="flow">接收加载成功和失败事件的核心流程.</param>
        /// <param name="onReady">SDK 可用后启动首轮预加载的宿主回调.</param>
        public void Initialize(AdFlow flow, Action onReady)
        {
            // 订阅必须早于初始化, 以便同步返回或外部已初始化时都能启动首轮加载.
            this._flow = flow;
            this._onReady = onReady;
            MaxSdkCallbacks.OnSdkInitializedEvent += OnInitialized;
            MaxSdkCallbacks.Rewarded.OnAdLoadedEvent += OnLoaded;
            MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent += OnLoadFailed;
            MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent += OnReward;
            MaxSdkCallbacks.Rewarded.OnAdHiddenEvent += OnHidden;
            MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent += OnDisplayFailed;
            MaxSdkCallbacks.Interstitial.OnAdLoadedEvent += OnInterstitialLoaded;
            MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent += OnInterstitialLoadFailed;
            MaxSdkCallbacks.Interstitial.OnAdHiddenEvent += OnInterstitialHidden;
            MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent += OnInterstitialDisplayFailed;

            // 复用游戏已初始化的 SDK, 首次接入则等待 MAX 自己的就绪通知.
            if (MaxSdk.IsInitialized())
            {
                OnInitialized(null);
                return;
            }

            MaxSdk.InitializeSdk();
        }

        /// <summary>SDK 就绪时仅通知宿主一次.</summary>
        /// <param name="configuration">MAX 回传的设备配置.</param>
        private void OnInitialized(MaxSdkBase.SdkConfiguration configuration)
        {
            // 先取走委托, 重复就绪通知不会再次启动宿主.
            var ready = this._onReady;
            this._onReady = null;
            ready?.Invoke();
        }

        /// <summary>按格式请求对应的全屏广告单元.</summary>
        /// <param name="format">本轮请求的广告格式.</param>
        /// <param name="adUnitId">本轮路由选定的单元 ID.</param>
        public void Load(AdFormat format, string adUnitId)
        {
            // 路由配置错误时由预加载流程记录异常并释放在途状态.
            if (format == AdFormat.INTER)
            {
                MaxSdk.LoadInterstitial(adUnitId);
                return;
            }

            if (format != AdFormat.REWARDED)
            {
                throw new NotSupportedException($"MAX 全屏适配器无法加载 {format}.");
            }

            MaxSdk.LoadRewardedAd(adUnitId);
        }

        /// <summary>向 MAX 复核指定格式的单元是否可展示.</summary>
        /// <param name="format">待查询的广告格式.</param>
        /// <param name="adUnitId">待查询的单元 ID.</param>
        /// <returns>格式匹配且 MAX 持有广告时为 true.</returns>
        public bool IsReady(AdFormat format, string adUnitId)
        {
            if (format == AdFormat.INTER)
            {
                return MaxSdk.IsInterstitialReady(adUnitId);
            }

            return format == AdFormat.REWARDED && MaxSdk.IsRewardedAdReady(adUnitId);
        }

        /// <summary>按核心实际占用的单元和业务版位展示全屏广告.</summary>
        /// <param name="session">接收奖励、关闭或展示失败的本次会话.</param>
        public void Show(AdShowSession session)
        {
            // 先保存会话, 使同步到达的 MAX 事件也能找到本次业务请求.
            this._session = session;
            try
            {
                if (session.Format == AdFormat.INTER)
                {
                    MaxSdk.ShowInterstitial(session.AdUnitId, session.Placement);
                }
                else
                {
                    MaxSdk.ShowRewardedAd(session.AdUnitId, session.Placement);
                }

                // ReSharper restore AccessToStaticMemberViaDerivedType
#if UNITY_EDITOR && ENABLE_INPUT_SYSTEM && !ENABLE_LEGACY_INPUT_MANAGER
                ConfigurePreviewInput(session.Format);
#endif
            }
            catch
            {
                // 同步失败交由核心记录和释放. 若回调已开始新会话, 保留其引用.
                if (this._session == session)
                {
                    this._session = null;
                }

                throw;
            }
        }

#if UNITY_EDITOR && ENABLE_INPUT_SYSTEM && !ENABLE_LEGACY_INPUT_MANAGER
        /// <summary>MAX 8.7.1 的预览窗口自带旧输入模块, 在仅启用新输入系统的编辑器中接管按钮输入.</summary>
        /// <param name="format">用于定位 MAX 刚创建的对应格式预览窗口.</param>
        private static void ConfigurePreviewInput(AdFormat format)
        {
            // 只调整 MAX 预览对象. 游戏场景自身的事件系统由调用方管理.
            var preview = UnityEngine.GameObject.Find(format == AdFormat.INTER ? "Interstitial(Clone)" : "Rewarded(Clone)");
            var legacy = preview?.GetComponentInChildren<UnityEngine.EventSystems.StandaloneInputModule>();
            if (legacy != null)
            {
                legacy.enabled = false;
                legacy.gameObject.AddComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            }
        }
#endif

        /// <summary>按回传单元更新库存.</summary>
        /// <param name="id">实际加载的单元 ID.</param>
        /// <param name="info">MAX 回传的广告信息.</param>
        private void OnLoaded(string id, MaxSdkBase.AdInfo info)
        {
            this._flow.OnAdLoaded(AdFormat.REWARDED, id);
        }

        /// <summary>交回失败单元, 由核心决定是否加载兜底.</summary>
        /// <param name="id">失败的单元 ID.</param>
        /// <param name="error">MAX 加载错误.</param>
        private void OnLoadFailed(string id, MaxSdkBase.ErrorInfo error)
        {
            AdsLog.Warn($"MAX 激励加载失败, adUnitId={id}, error={error}.");
            this._flow.OnAdLoadFailed(AdFormat.REWARDED, id);
        }

        /// <summary>由核心向本次激励会话交付一次奖励.</summary>
        /// <param name="id">发放奖励的单元 ID.</param>
        /// <param name="reward">MAX 返回的奖励信息.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnReward(string id, MaxSdkBase.Reward reward, MaxSdkBase.AdInfo info)
        {
            if (MatchesSession(AdFormat.REWARDED, id, info))
            {
                this._session.OnRewardReceived();
            }
        }

        /// <summary>关闭时先解绑原会话, 允许游戏在关闭回调中再次发起展示.</summary>
        /// <param name="id">关闭的单元 ID.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnHidden(string id, MaxSdkBase.AdInfo info)
        {
            TakeSession(AdFormat.REWARDED, id, info)?.OnAdClosed();
        }

        /// <summary>释放展示失败的会话, 让游戏恢复入口.</summary>
        /// <param name="id">展示失败的单元 ID.</param>
        /// <param name="error">MAX 展示错误.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnDisplayFailed(string id, MaxSdkBase.ErrorInfo error, MaxSdkBase.AdInfo info)
        {
            AdsLog.Warn($"MAX 激励展示失败, adUnitId={id}, error={error}.");
            TakeSession(AdFormat.REWARDED, id, info)?.OnAdDisplayFailed();
        }

        /// <summary>插屏加载成功时更新对应单元库存.</summary>
        /// <param name="id">加载成功的单元 ID.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnInterstitialLoaded(string id, MaxSdkBase.AdInfo info)
        {
            this._flow.OnAdLoaded(AdFormat.INTER, id);
        }

        /// <summary>插屏加载失败时由插屏路由决定是否加载兜底.</summary>
        /// <param name="id">失败的单元 ID.</param>
        /// <param name="error">MAX 加载错误.</param>
        private void OnInterstitialLoadFailed(string id, MaxSdkBase.ErrorInfo error)
        {
            AdsLog.Warn($"MAX 插屏加载失败, adUnitId={id}, error={error}.");
            this._flow.OnAdLoadFailed(AdFormat.INTER, id);
        }

        /// <summary>关闭已匹配的插屏会话并由其路由安排补货.</summary>
        /// <param name="id">关闭的单元 ID.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnInterstitialHidden(string id, MaxSdkBase.AdInfo info)
        {
            TakeSession(AdFormat.INTER, id, info)?.OnAdClosed();
        }

        /// <summary>插屏展示失败时通知游戏结束本次请求.</summary>
        /// <param name="id">展示失败的单元 ID.</param>
        /// <param name="error">MAX 展示错误.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnInterstitialDisplayFailed(string id, MaxSdkBase.ErrorInfo error, MaxSdkBase.AdInfo info)
        {
            AdsLog.Warn($"MAX 插屏展示失败, adUnitId={id}, error={error}.");
            TakeSession(AdFormat.INTER, id, info)?.OnAdDisplayFailed();
        }

        /// <summary>按格式、单元和平台提供的版位核对当前会话.</summary>
        /// <param name="format">回调所属格式.</param>
        /// <param name="id">回调所属单元 ID.</param>
        /// <param name="info">可能包含展示版位的广告信息.</param>
        /// <returns>回调属于当前展示时为 true.</returns>
        private bool MatchesSession(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            var session = this._session;
            return session != null && session.Format == format && session.AdUnitId == id &&
                (string.IsNullOrEmpty(info?.Placement) || session.Placement == info.Placement);
        }

        /// <summary>终态事件只取走对应的会话.</summary>
        /// <param name="id">平台回传的单元 ID.</param>
        /// <param name="format">平台回调所属格式.</param>
        /// <param name="info">可能包含展示版位的广告信息.</param>
        /// <returns>匹配的展示会话, 重复关闭或其他单元的回调返回 null.</returns>
        private AdShowSession TakeSession(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            var session = this._session;
            if (!MatchesSession(format, id, info))
            {
                return null;
            }

            this._session = null;
            return session;
        }

        /// <summary>退出游戏或初始化中断时解除 MAX 静态事件订阅.</summary>
        public void Dispose()
        {
            MaxSdkCallbacks.OnSdkInitializedEvent -= OnInitialized;
            MaxSdkCallbacks.Rewarded.OnAdLoadedEvent -= OnLoaded;
            MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent -= OnLoadFailed;
            MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent -= OnReward;
            MaxSdkCallbacks.Rewarded.OnAdHiddenEvent -= OnHidden;
            MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent -= OnDisplayFailed;
            MaxSdkCallbacks.Interstitial.OnAdLoadedEvent -= OnInterstitialLoaded;
            MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent -= OnInterstitialLoadFailed;
            MaxSdkCallbacks.Interstitial.OnAdHiddenEvent -= OnInterstitialHidden;
            MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent -= OnInterstitialDisplayFailed;
            this._onReady = null;
            this._session = null;
        }
    }
}
#endif
