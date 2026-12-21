using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Platform.Contracts;
#if !UNITY_5_3_OR_NEWER
using LSFramework.Ads.Test.Simulated;
#endif

namespace LSFramework.Ads.Platform.Max
{
    /// <summary>将 MAX 激励和插屏的加载结果交给库存, 将展示回调交给发起它的会话.</summary>
    public sealed class MaxFullScreenPlatform : IAdLoader, IAdPresenter, IDisposable
    {
        private readonly Func<Task> _nextFrame; // 由宿主提供真实的下一帧, 离线测试可单步推进.
        private AdFlow _flow; // 接收平台加载结果的核心流程.
        private Action _onReady; // 兼容旧 Initialize 入口时等待 MAX 就绪的预加载回调.
        private MaxSdkLifecycle _lifecycle; // 兼容 Initialize 入口自行创建的生命周期, 新运行时由外部持有.
        private ShowBinding _current; // 即使收益先到, 仍保留当前展示的素材和渠道以校验奖励归属.
        private readonly List<ShowBinding> _awaitingRevenue = new List<ShowBinding>(); // 等待收益回调的原展示记录, 包括已关闭会话.
        private const int MaxPendingPerUnit = 32; // 单个广告单元最多保留的待归因会话数.
        private readonly Dictionary<(AdFormat, string), int> _unmatched = new Dictionary<(AdFormat, string), int>(); // 超出保留上限后各单元仍待排空的收益事件数.
        public bool ReturnsLoadId => false; // MAX 加载回调只提供单元和平台信息, SDK 的请求键由库存持有.

        private sealed class ShowBinding
        {
            internal AdShowSession Session; // 奖励和收益所对应的原展示会话.
            internal string Creative; // MAX 在确认展示时提供的素材标识.
            internal string Network; // 本次展示的广告网络名称.

            /// <summary>排除同单元、同版位下素材或渠道明确不同的迟到回调.</summary>
            /// <param name="info">MAX 对本次奖励或收益提供的广告信息.</param>
            /// <returns>双方可用的素材和渠道均一致时为真, 缺少字段时沿用单元和版位匹配.</returns>
            internal bool MatchesCreative(MaxSdkBase.AdInfo info)
            {
                if (!string.IsNullOrEmpty(this.Creative) && !string.IsNullOrEmpty(info?.CreativeIdentifier) &&
                    this.Creative != info.CreativeIdentifier)
                    return false;

                return string.IsNullOrEmpty(this.Network) || string.IsNullOrEmpty(info?.NetworkName) || this.Network == info.NetworkName;
            }
        }

        /// <summary>使用宿主的帧调度处理 MAX 隐藏后才到达的激励奖励.</summary>
        /// <param name="nextFrame">在 Unity 下一帧主线程完成的等待任务.</param>
        public MaxFullScreenPlatform(Func<Task> nextFrame)
        {
            this._nextFrame = nextFrame ?? throw new ArgumentNullException(nameof(nextFrame));
        }

        // MAX 用 MaxSdk 的平台相关基类提供同名静态 API, 须经 MaxSdk 调用才能随构建平台切换实现.
        // ReSharper disable AccessToStaticMemberViaDerivedType
        /// <summary>仅绑定已启用格式的 MAX 广告事件, 不触发 SDK 初始化.</summary>
        /// <param name="flow">接收加载成功和失败事件的核心流程.</param>
        public void Bind(AdFlow flow)
        {
            if (flow == null)
                throw new ArgumentNullException(nameof(flow));
            if (ReferenceEquals(this._flow, flow))
                return;
            if (this._flow != null)
                throw new InvalidOperationException("MAX 全屏适配器已经绑定其他流程.");

            // 只绑定一次格式事件, 生命周期由 AdSdkRuntime 或兼容 Initialize 入口独立管理.
            this._flow = flow;

            // 只绑定已配置单元的格式, 退出时按同一配置解除订阅.
            if (flow.HandlesFormat(AdFormat.REWARDED))
            {
                MaxSdkCallbacks.Rewarded.OnAdDisplayedEvent += OnRewardedDisplayed;
                MaxSdkCallbacks.Rewarded.OnAdClickedEvent += OnRewardedClicked;
                MaxSdkCallbacks.Rewarded.OnAdRevenuePaidEvent += OnRewardedRevenue;
                MaxSdkCallbacks.Rewarded.OnAdLoadedEvent += OnLoaded;
                MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent += OnLoadFailed;
                MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent += OnReward;
                MaxSdkCallbacks.Rewarded.OnAdHiddenEvent += OnHidden;
                MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent += OnDisplayFailed;
            }
            if (flow.HandlesFormat(AdFormat.INTER))
            {
                MaxSdkCallbacks.Interstitial.OnAdDisplayedEvent += OnInterstitialDisplayed;
                MaxSdkCallbacks.Interstitial.OnAdClickedEvent += OnInterstitialClicked;
                MaxSdkCallbacks.Interstitial.OnAdRevenuePaidEvent += OnInterstitialRevenue;
                MaxSdkCallbacks.Interstitial.OnAdLoadedEvent += OnInterstitialLoaded;
                MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent += OnInterstitialLoadFailed;
                MaxSdkCallbacks.Interstitial.OnAdHiddenEvent += OnInterstitialHidden;
                MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent += OnInterstitialDisplayFailed;
            }
        }

        /// <summary>兼容旧测试入口, 绑定格式事件后自行创建 MAX 生命周期并在就绪时启动预加载.</summary>
        /// <param name="flow">接收平台事件的核心流程.</param>
        /// <param name="onReady">MAX 就绪后启动首轮预加载的回调.</param>
        public void Initialize(AdFlow flow, Action onReady)
        {
            // 新运行时直接调用 Bind 并由 AdSdkRuntime 推进 +10/+5 帧, 不经过此兼容入口.
            this.Bind(flow);
            if (this._lifecycle != null)
                return;

            this._onReady = onReady;
            this._lifecycle = new MaxSdkLifecycle(TimeSpan.Zero);
            this._lifecycle.Changed += this.OnLifecycleChanged;
            this._lifecycle.Start();
        }

        /// <summary>兼容入口收到 MAX 就绪通知时仅启动一次预加载.</summary>
        private void OnLifecycleChanged()
        {
            if (this._lifecycle?.IsReady != true)
                return;

            // 先取走回调, 重复状态通知不会再次启动宿主.
            var ready = this._onReady;
            this._onReady = null;
            ready?.Invoke();
        }

        /// <summary>按格式请求对应的全屏广告单元.</summary>
        /// <param name="format">本轮请求的广告格式.</param>
        /// <param name="adUnitId">本轮实际请求的单元 ID.</param>
        /// <param name="loadId">本次请求的 SDK 标识, 仅用于定位发单异常.</param>
        public void Load(AdFormat format, string adUnitId, string loadId)
        {
            // 单元配置错误时由预加载流程记录异常并释放在途状态.
            if (format == AdFormat.INTER)
            {
                MaxSdk.LoadInterstitial(adUnitId);
                return;
            }

            if (format != AdFormat.REWARDED)
            {
                throw new NotSupportedException($"MAX 全屏适配器无法加载 {format}, loadId={loadId}.");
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
            this._current = new ShowBinding { Session = session };
            var key = (session.Format, session.AdUnitId);
            if (this._unmatched.TryGetValue(key, out var outstanding))
            {
                this._unmatched[key] = outstanding + 1;
            }
            else
            {
                this._awaitingRevenue.Add(this._current);
                if (this._awaitingRevenue.Count > MaxPendingPerUnit &&
                    this._awaitingRevenue.FindAll(item => (item.Session.Format, item.Session.AdUnitId) == key).Count > MaxPendingPerUnit)
                {
                    this._unmatched[key] = this._awaitingRevenue.RemoveAll(item => (item.Session.Format, item.Session.AdUnitId) == key);
                    AdsLog.Warn($"待结算会话超过上限, format={session.Format}, id={session.AdUnitId}, 等待该单元收益排空.");
                }
            }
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
            }
            catch
            {
                // 同步失败交由核心记录和释放. 保留已经进入补奖等待的会话和回调中新开的展示.
                if (this._current?.Session == session && !session.IsWaitingForReward)
                {
                    this._current = null;
                    ForgetUnconfirmedShow(session);
                }

                throw;
            }
        }

        /// <summary>按格式转交 MAX 展示回调.</summary>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">MAX 本次展示信息.</param>
        private void OnRewardedDisplayed(string id, MaxSdkBase.AdInfo info)
        {
            RecordDisplay(AdFormat.REWARDED, id, info);
        }

        /// <summary>将当前激励的每次有效点击交给原展示会话.</summary>
        /// <param name="id">MAX 返回的激励单元.</param>
        /// <param name="info">用于匹配本次展示版位的信息.</param>
        private void OnRewardedClicked(string id, MaxSdkBase.AdInfo info)
        {
            if (MatchesSession(AdFormat.REWARDED, id, info))
                this._current.Session.OnAdClicked();
        }

        /// <summary>按格式转交 MAX 收益回调.</summary>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">MAX 本次展示信息.</param>
        private void OnRewardedRevenue(string id, MaxSdkBase.AdInfo info)
        {
            RecordRevenue(AdFormat.REWARDED, id, info);
        }

        /// <summary>按格式转交 MAX 展示回调.</summary>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">MAX 本次展示信息.</param>
        private void OnInterstitialDisplayed(string id, MaxSdkBase.AdInfo info)
        {
            RecordDisplay(AdFormat.INTER, id, info);
        }

        /// <summary>将当前插屏的每次有效点击交给原展示会话.</summary>
        /// <param name="id">MAX 返回的插屏单元.</param>
        /// <param name="info">用于匹配本次展示版位的信息.</param>
        private void OnInterstitialClicked(string id, MaxSdkBase.AdInfo info)
        {
            if (MatchesSession(AdFormat.INTER, id, info))
                this._current.Session.OnAdClicked();
        }

        /// <summary>按格式转交 MAX 收益回调.</summary>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">MAX 本次展示信息.</param>
        private void OnInterstitialRevenue(string id, MaxSdkBase.AdInfo info)
        {
            RecordRevenue(AdFormat.INTER, id, info);
        }

        /// <summary>记录实际展示和可用于后续收益归属的素材信息.</summary>
        /// <param name="format">回调格式.</param>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">MAX 展示信息.</param>
        private void RecordDisplay(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            if (!MatchesSession(format, id, info))
            {
                return;
            }
            // 先绑定原会话的素材和渠道, 防止展示事件接收器重入后把信息写到下一次展示.
            var session = this._current.Session;
            if (session.WasDisplayed)
                return;
            this._current.Creative = info?.CreativeIdentifier;
            this._current.Network = info?.NetworkName;
            session.OnDisplayed();
        }

        /// <summary>在未结算展示中匹配收益, MAX 缺少展示流水号时只确认唯一归属.</summary>
        /// <param name="format">回调格式.</param>
        /// <param name="id">实际广告单元 ID.</param>
        /// <param name="info">收入, 渠道, 素材和版位信息.</param>
        private void RecordRevenue(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            // 收益可能晚于关闭, 先核对本次运行登记的单元, 再匹配待结算记录.
            if (!OwnsCallback(format, id, info))
                return;

            // 无效金额不能消耗待结算关联, 同一展示仍可能收到有效收入.
            if (info == null || !(info.Revenue >= 0 && info.Revenue <= double.MaxValue))
            {
                return;
            }
            if (ConsumeUnmatched(format, id))
            {
                this._flow.OnUnmatchedRevenue(format, id, info.Revenue, info.NetworkName, info.RevenuePrecision);
                AdsLog.Warn($"收益归属已超出保留范围, format={format}, id={id}, USD={info.Revenue}.");
                return;
            }
            // 先按格式和单元限定范围, 再用平台实际给出的字段区分相邻两次展示.
            ShowBinding match = null;
            foreach (var item in this._awaitingRevenue)
            {
                var session = item.Session;
                if (session.Format != format || session.AdUnitId != id ||
                    (!string.IsNullOrEmpty(info.Placement) && session.Placement != info.Placement) ||
                    !item.MatchesCreative(info))
                {
                    continue;
                }
                if (match != null)
                {
                    this._flow.OnUnmatchedRevenue(format, id, info.Revenue, info.NetworkName, info.RevenuePrecision);
                    AdsLog.Warn($"收益归属不唯一, format={format}, id={id}, USD={info.Revenue}, 跳过会话归因.");
                    return;
                }
                match = item;
            }
            if (match == null)
            {
                this._flow.OnUnmatchedRevenue(format, id, info.Revenue, info.NetworkName, info.RevenuePrecision);
                AdsLog.Warn($"收益没有对应的待结算展示, format={format}, id={id}.");
                return;
            }
            this._awaitingRevenue.Remove(match);
            match.Session.OnRevenuePaid(info.Revenue, info.NetworkName, info.RevenuePrecision);
        }

        /// <summary>未发生展示时释放收益等待记录.</summary>
        /// <param name="session">关闭、展示失败或调用异常时已解绑的原会话.</param>
        private void ForgetUnconfirmedShow(AdShowSession session)
        {
            if (session != null && !session.WasDisplayed && !ConsumeUnmatched(session.Format, session.AdUnitId))
            {
                this._awaitingRevenue.RemoveAll(binding => binding.Session == session);
            }
        }

        /// <summary>对超出保留范围的单元核销一条结果, 避免迟到收入归给新的展示.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="id">实际广告单元.</param>
        /// <returns>该单元还有只能计数的未结算展示时返回 true.</returns>
        private bool ConsumeUnmatched(AdFormat format, string id)
        {
            var key = (format, id);
            if (!this._unmatched.TryGetValue(key, out var outstanding))
            {
                return false;
            }
            if (outstanding == 1)
            {
                this._unmatched.Remove(key);
            }
            else
            {
                this._unmatched[key] = outstanding - 1;
            }
            return true;
        }

        /// <summary>按回传单元更新库存.</summary>
        /// <param name="id">实际加载的单元 ID.</param>
        /// <param name="info">MAX 回传的广告信息.</param>
        private void OnLoaded(string id, MaxSdkBase.AdInfo info)
        {
            ReportLoaded(AdFormat.REWARDED, id, info);
        }

        /// <summary>交回失败单元和原因, 由库存层处理重试.</summary>
        /// <param name="id">失败的单元 ID.</param>
        /// <param name="error">MAX 加载错误.</param>
        private void OnLoadFailed(string id, MaxSdkBase.ErrorInfo error)
        {
            ReportLoadFailure(AdFormat.REWARDED, id, error);
        }

        /// <summary>仅为原激励会话记录有效奖励, 允许 MAX 在隐藏后的一帧内补报.</summary>
        /// <param name="id">发放奖励的单元 ID.</param>
        /// <param name="reward">MAX 返回的奖励信息.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnReward(string id, MaxSdkBase.Reward reward, MaxSdkBase.AdInfo info)
        {
            if (MatchesSession(AdFormat.REWARDED, id, info) && this._current.MatchesCreative(info))
            {
                this._current.Session.OnRewardReceived();
            }
        }

        /// <summary>激励隐藏时确认关闭, 仅在已展示但尚未收到奖励时多等一帧.</summary>
        /// <param name="id">关闭的单元 ID.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnHidden(string id, MaxSdkBase.AdInfo info)
        {
            // 先校验单元和版位. 重复隐藏不重新安排等待, 也不能提前结束原会话.
            if (!MatchesSession(AdFormat.REWARDED, id, info) || this._current.Session.IsWaitingForReward)
                return;

            var session = this._current.Session;
            if (session.TryBeginRewardWait())
            {
                _ = FinishRewardedNextFrameAsync(session);
                return;
            }

            // 已经收到奖励或未确认展示时, 直接结束这一次请求.
            this._current = null;
            ForgetUnconfirmedShow(session);
            session.OnAdClosed();
        }

        /// <summary>在原会话的奖励等待窗口结束时结算, 退出后到达的延迟任务直接失效.</summary>
        /// <param name="session">收到隐藏事件时持有全屏权的激励会话.</param>
        /// <returns>单帧等待及本次业务结算完成时结束的任务.</returns>
        private async Task FinishRewardedNextFrameAsync(AdShowSession session)
        {
            // 部分设备先回调隐藏再补发奖励. 调度异常时仍要释放库存并恢复游戏操作.
            try
            {
                await this._nextFrame();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"等待激励奖励失败, id={session.AdUnitId}, placement={session.Placement}, 按已有结果结束. {exception}");
            }

            // 比对会话实例, 避免同一单元被复用后旧任务误关新广告. 先解绑再允许回调重入.
            if (this._current == null || this._current.Session != session)
                return;
            this._current = null;
            session.OnAdClosed();
        }

        /// <summary>释放展示失败的会话, 让游戏恢复入口.</summary>
        /// <param name="id">展示失败的单元 ID.</param>
        /// <param name="error">MAX 展示错误.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnDisplayFailed(string id, MaxSdkBase.ErrorInfo error, MaxSdkBase.AdInfo info)
        {
            ReportDisplayFailure(AdFormat.REWARDED, id, error, info);
        }

        /// <summary>插屏加载成功时更新对应单元库存.</summary>
        /// <param name="id">加载成功的单元 ID.</param>
        /// <param name="info">MAX 返回的广告信息.</param>
        private void OnInterstitialLoaded(string id, MaxSdkBase.AdInfo info)
        {
            ReportLoaded(AdFormat.INTER, id, info);
        }

        /// <summary>仅为本流程登记过的单元读取竞价响应, 加载批次仍由库存核验.</summary>
        /// <param name="format">回调订阅对应的格式.</param>
        /// <param name="id">加载完成的单元标识.</param>
        /// <param name="info">当前加载的渠道信息及响应容器.</param>
        private void ReportLoaded(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            if (OwnsCallback(format, id, info))
                this._flow.OnAdLoaded(format, id, null, MaxAdDetails.Read(info, info?.WaterfallInfo));
        }

        /// <summary>插屏加载失败时将失败原因交给对应的加载流程.</summary>
        /// <param name="id">失败的单元 ID.</param>
        /// <param name="error">MAX 加载错误.</param>
        private void OnInterstitialLoadFailed(string id, MaxSdkBase.ErrorInfo error)
        {
            ReportLoadFailure(AdFormat.INTER, id, error);
        }

        /// <summary>两种格式共用同一失败入口, 不序列化 MAX 原始对象.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="id">失败单元.</param>
        /// <param name="error">本次加载返回的错误及渠道响应.</param>
        private void ReportLoadFailure(AdFormat format, string id, MaxSdkBase.ErrorInfo error)
        {
            // 失败回调没有 AdInfo, 只按订阅格式和单元判断归属.
            if (!OwnsCallback(format, id, null))
                return;

            AdsLog.Warn($"MAX 加载失败, format={format}, adUnitId={id}, code={error?.Code}.");
            // 只有 MAX 明确拒绝该单元才禁用它, 缺少错误详情时继续执行正常的失败策略.
            this._flow.OnAdLoadFailed(format, id, error?.Message, error?.Code != MaxSdkBase.ErrorCode.InvalidAdUnitId,
                (int?)error?.Code, info: MaxAdDetails.Read(null, error?.WaterfallInfo));
        }

        /// <summary>关闭已匹配的插屏会话并由备货流程安排补货.</summary>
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
            ReportDisplayFailure(AdFormat.INTER, id, error, info);
        }

        /// <summary>仅向匹配的展示会话转交通用错误码与说明.</summary>
        /// <param name="format">失败回调所属的广告格式.</param>
        /// <param name="id">平台返回的单元 ID.</param>
        /// <param name="error">平台报告的展示错误.</param>
        /// <param name="info">用于核对展示版位的广告信息.</param>
        private void ReportDisplayFailure(AdFormat format, string id, MaxSdkBase.ErrorInfo error, MaxSdkBase.AdInfo info)
        {
            // 与正常关闭共用一次会话匹配, 重复或迟到的失败不能结束其他展示.
            var session = TakeSession(format, id, info);
            if (session == null)
            {
                AdsLog.Warn($"忽略未匹配的 MAX 展示失败, format={format}, id={id}, code={error?.Code}.");
                return;
            }

            // TakeSession 已经解绑原会话, 核心结束回调中可以立即开始另一场展示.
            session.OnAdDisplayFailed((int?)error?.Code, error?.Message,
                MaxAdDetails.Read(info, null));
        }

        /// <summary>先按实际登记的格式和单元分流, 平台提供第二个单元标识时要求两者一致.</summary>
        /// <param name="format">MAX 静态事件所属格式.</param>
        /// <param name="id">回调参数中的广告单元.</param>
        /// <param name="info">可选的广告信息, 加载失败时为空.</param>
        /// <returns>本流程仍持有该单元且回调标识一致时为真.</returns>
        private bool OwnsCallback(AdFormat format, string id, MaxSdkBase.AdInfo info) =>
            this._flow?.OwnsUnit(format, id) == true &&
            (string.IsNullOrEmpty(info?.AdUnitIdentifier) || info.AdUnitIdentifier == id);

        /// <summary>按格式、单元和平台提供的版位核对当前会话.</summary>
        /// <param name="format">回调所属格式.</param>
        /// <param name="id">回调所属单元 ID.</param>
        /// <param name="info">可能包含展示版位的广告信息.</param>
        /// <returns>回调属于当前展示时为 true.</returns>
        private bool MatchesSession(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            var session = this._current?.Session;
            return session != null && session.Format == format && session.AdUnitId == id && OwnsCallback(format, id, info) &&
                (string.IsNullOrEmpty(info?.Placement) || session.Placement == info.Placement);
        }

        /// <summary>终态事件只取走对应的会话.</summary>
        /// <param name="id">平台回传的单元 ID.</param>
        /// <param name="format">平台回调所属格式.</param>
        /// <param name="info">可能包含展示版位的广告信息.</param>
        /// <returns>匹配的展示会话, 重复关闭或其他单元的回调返回 null.</returns>
        private AdShowSession TakeSession(AdFormat format, string id, MaxSdkBase.AdInfo info)
        {
            if (!MatchesSession(format, id, info) || this._current.Session.IsWaitingForReward)
            {
                return null;
            }

            var session = this._current.Session;
            this._current = null;
            // 关闭和失败共用终态清理. 未确认的旧会话不能继续参与同单元下一次收入的唯一匹配.
            ForgetUnconfirmedShow(session);
            return session;
        }

        /// <summary>退出游戏或初始化中断时解除 MAX 静态事件订阅.</summary>
        public void Dispose()
        {
            // 与启动时使用相同的格式判断. 即使启动中断, 已完成的订阅也能逐一移除.
            if (this._flow?.HandlesFormat(AdFormat.REWARDED) == true)
            {
                MaxSdkCallbacks.Rewarded.OnAdDisplayedEvent -= OnRewardedDisplayed;
                MaxSdkCallbacks.Rewarded.OnAdClickedEvent -= OnRewardedClicked;
                MaxSdkCallbacks.Rewarded.OnAdRevenuePaidEvent -= OnRewardedRevenue;
                MaxSdkCallbacks.Rewarded.OnAdLoadedEvent -= OnLoaded;
                MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent -= OnLoadFailed;
                MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent -= OnReward;
                MaxSdkCallbacks.Rewarded.OnAdHiddenEvent -= OnHidden;
                MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent -= OnDisplayFailed;
            }
            if (this._flow?.HandlesFormat(AdFormat.INTER) == true)
            {
                MaxSdkCallbacks.Interstitial.OnAdDisplayedEvent -= OnInterstitialDisplayed;
                MaxSdkCallbacks.Interstitial.OnAdClickedEvent -= OnInterstitialClicked;
                MaxSdkCallbacks.Interstitial.OnAdRevenuePaidEvent -= OnInterstitialRevenue;
                MaxSdkCallbacks.Interstitial.OnAdLoadedEvent -= OnInterstitialLoaded;
                MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent -= OnInterstitialLoadFailed;
                MaxSdkCallbacks.Interstitial.OnAdHiddenEvent -= OnInterstitialHidden;
                MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent -= OnInterstitialDisplayFailed;
            }

            // 兼容入口自建的生命周期由适配器解除订阅并关闭等待超时.
            if (this._lifecycle != null)
            {
                this._lifecycle.Changed -= this.OnLifecycleChanged;
                this._lifecycle.Dispose();
                this._lifecycle = null;
            }

            // 已排队的静态回调即使迟到, 也无法再匹配旧流程或清理新会话.
            this._flow = null;
            this._onReady = null;
            this._awaitingRevenue.Clear();
            this._unmatched.Clear();
            this._current = null;
        }
    }
}
