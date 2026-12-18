using System;
using System.Diagnostics;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Inventory.Loading
{
    /// <summary>协调单个广告单元的预加载. 宿主须在同一调度线程上发起请求并转交平台回调.</summary>
    public sealed class AdPreloader
    {
        private readonly AdInventory _inventory; // 预加载与展示共用的单元库存.
        private readonly IAdLoader _loader; // 向平台发出加载请求的接口.
        private readonly Func<TimeSpan> _elapsed; // 优先复用调度器时钟, 手动加载时使用独立秒表.
        internal AdLifecycleEvents Events { get; } // 该库存所有格式共享的事件转换入口, 关闭采集时为空.

        internal AdInventory Inventory => this._inventory;

        /// <summary>将预加载流程连接到共享库存和平台加载接口.</summary>
        /// <param name="inventory">供预加载、展示和平台回调共用的库存.</param>
        /// <param name="loader">负责发出加载请求的平台适配器.</param>
        /// <param name="tracker">可选的共享采集器.</param>
        /// <param name="scheduler">用于记录加载与缓存耗时的宿主时钟.</param>
        public AdPreloader(AdInventory inventory, IAdLoader loader, AdTracker tracker = null, IScheduler scheduler = null)
        {
            this._inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            this._loader = loader ?? throw new ArgumentNullException(nameof(loader));

            // 手动加载也需要单调时钟, 不额外创建延迟任务或后台线程.
            if (scheduler == null)
            {
                var clock = Stopwatch.StartNew();
                this._elapsed = () => clock.Elapsed;
            }
            else
                this._elapsed = () => scheduler.Elapsed;

            if (tracker?.Enabled == true)
                Events = new AdLifecycleEvents(tracker, this._elapsed);
        }

        /// <summary>仅在库存空闲时发起预加载, 避免重复请求正在加载、已就绪或已占用的单元.</summary>
        /// <param name="format">要预加载的广告格式.</param>
        /// <param name="adUnitId">要预加载的广告单元 ID.</param>
        /// <returns>本次已向平台发出请求时返回 true, 库存状态阻止此次请求时返回 false.</returns>
        public bool TryPreload(AdFormat format, string adUnitId)
        {
            // 单独请求一个单元时, 平台报告失败后只释放库存.
            return TryPreload(this._inventory.GetOrCreate(format, adUnitId), new AdLoadPlan(AdLoadReason.Preload), null);
        }

        /// <summary>发起单元预加载, 并为此次实际发出的请求登记失败处理.</summary>
        /// <param name="unit">本次请求的实际库存单元.</param>
        /// <param name="plan">本次加载计划, 包括重试来源.</param>
        /// <param name="completed">结束后报告成功或失败及原因, 仅对本次受理的请求调用.</param>
        /// <param name="commit">可选发单登记, 仅取得加载权后调用, 拒绝时撤销本次请求.</param>
        /// <returns>本次已向平台发出请求时返回 true, 已有库存阻止请求时返回 false.</returns>
        internal bool TryPreload(AdUnitInventory unit, AdLoadPlan plan, Action<AdLoadResult> completed, Func<long, bool> commit = null)
        {
            // 先在共享库存中取得加载资格. 同一单元再次进入这里时会看到已有状态, 避免多发平台请求.
            if (!unit.TryBeginLoad())
            {
                return false;
            }

            // 在生成真实加载键和通知外部接收器之前完成登记. 同步回调和加载异常均已占用本次额度.
            long? startedUtcMs = null;
            if (commit != null)
            {
                startedUtcMs = Events?.UtcNow ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!CommitRequest(unit, commit, startedUtcMs.Value))
                {
                    unit.CancelBeforeLoad();
                    return false;
                }
            }

            // 只为实际取得加载资格的请求登记策略和来源, 且先于平台可能同步返回的结果.
            var requestLoader = this._loader as IAdRequestLoader;
            var loadId = Events?.NewLoadId() ?? Guid.NewGuid().ToString("N");
            var source = new AdLoadContext(unit.Format, unit.AdUnitId, plan, loadId, this._elapsed());
            unit.LoadContext = source;
            unit.LoadCompleted = completed;
            Events?.LoadRequested(source, startedUtcMs);

            // 调用平台前单元已进入 Loading, 即使适配器在 Load 内同步回调, 也能找到这次在途请求.
            try
            {
                if (requestLoader != null)
                    requestLoader.Load(unit.Format, unit.AdUnitId, loadId);
                else
                    this._loader.Load(unit.Format, unit.AdUnitId);
            }
            catch (Exception exception)
            {
                // 请求未能发出, 无平台回调可等待. 恢复库存后交由调用方处理原异常.
                if (unit.State == AdUnitInventoryState.Loading && unit.LoadContext == source)
                {
                    Complete(unit, new AdLoadResult(source, this._elapsed(), exception.Message, threw: true));
                }
                AdsLog.Error($"调用加载接口异常, format={unit.Format}, adUnitId={unit.AdUnitId}, 库存状态={unit.State}. {exception}");
                throw;
            }

            return true;
        }

        /// <summary>隔离发单登记异常, 失败时由调用方归还加载权.</summary>
        /// <param name="unit">已获得加载权的单元.</param>
        /// <param name="commit">流程层提供的登记操作.</param>
        /// <param name="startedUtcMs">请求点位与登记操作共享的 UTC 毫秒.</param>
        /// <returns>允许发起本次加载时为真.</returns>
        private static bool CommitRequest(AdUnitInventory unit, Func<long, bool> commit, long startedUtcMs)
        {
            try
            {
                return commit(startedUtcMs);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"发单登记异常, format={unit.Format}, id={unit.AdUnitId}, 撤销请求. {exception}");
                return false;
            }
        }

        /// <summary>将成功回调交给已登记的单元, 由库存判断是否仍在等待加载结果.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId)
        {
            OnAdLoaded(format, adUnitId, null);
        }

        /// <summary>校验回调所属请求, 成功时固定库存就绪时刻.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">广告单元.</param>
        /// <param name="loadId">发单时的请求标识, 旧平台传空.</param>
        /// <param name="info">本次加载的渠道、估值及响应.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId, string loadId, AdPlatformInfo info = default)
        {
            if (!TryGetLoadingUnit(format, adUnitId, loadId, nameof(OnAdLoaded), out var unit))
                return;

            // 就绪时间和请求耗时使用同一次时钟读数.
            var now = this._elapsed();
            Complete(unit, new AdLoadResult(unit.LoadContext.WithLoadedAt(now, info.ValidValueUsd), now, info: info));
        }

        /// <summary>平台明确报告加载失败时释放对应的在途请求. 业务等待超时仍需等待平台结果.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="reason">平台回传的失败原因.</param>
        /// <param name="canRetry">配置错误等不可恢复的失败传入 false.</param>
        /// <param name="errorCode">可选的平台原始数值错误码.</param>
        /// <param name="loadId">支持关联的平台必须回传原始标识.</param>
        /// <param name="info">失败回调提供的渠道响应.</param>
        public void OnAdLoadFailed(AdFormat format, string adUnitId, string reason = null,
            bool canRetry = true, int? errorCode = null, string loadId = null, AdPlatformInfo info = default)
        {
            // 迟到或归属不明的失败回调不能释放库存, 也不能触发策略.
            if (!TryGetLoadingUnit(format, adUnitId, loadId, nameof(OnAdLoadFailed), out var unit))
                return;

            Complete(unit, new AdLoadResult(unit.LoadContext, this._elapsed(), reason, errorCode, canRetry, info: info));
        }

        /// <summary>成功、平台失败和调用异常统一结算一次, 先改变库存再通知外部.</summary>
        /// <param name="unit">已核对归属的在途单元.</param>
        /// <param name="result">包含请求来源及耗时的终态.</param>
        private void Complete(AdUnitInventory unit, AdLoadResult result)
        {
            // 离开 Loading 会清除回调, 先取出本次通知.
            var completed = unit.LoadCompleted;
            if (result.Success)
            {
                unit.LoadContext = result.Source;
                unit.MarkLoaded();
            }
            else
            {
                unit.MarkLoadFailed();
                if (!result.CanRetry)
                {
                    unit.Retry.Disable();
                    AdsLog.Error($"平台拒绝加载, format={unit.Format}, id={unit.AdUnitId}, code={result.ErrorCode}, 本次运行停止请求.");
                }
                else if (!result.Threw)
                    AdsLog.Warn($"平台报告加载失败, format={unit.Format}, adUnitId={unit.AdUnitId}, 库存已恢复空闲.");
            }

            // 后续重试或换档可能同步发单, 先发出本次终态事件.
            Events?.LoadCompleted(result, unit.ConsecutiveFailures);
            completed?.Invoke(result);
        }

        /// <summary>按平台回调查找在途请求, 记录并忽略无法与在途请求对应的回调.</summary>
        /// <param name="format">回调所属的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="loadId">平台返回的请求标识.</param>
        /// <param name="callbackName">用于日志定位的回调名称.</param>
        /// <param name="unit">查找到的库存, 仅在返回 true 时可用于处理本次回调.</param>
        /// <returns>指定单元正在等待加载结果时返回 true.</returns>
        private bool TryGetLoadingUnit(AdFormat format, string adUnitId, string loadId, string callbackName, out AdUnitInventory unit)
        {
            // 回调只能更新原请求登记的库存. 格式或 ID 对不上时记录回调信息, 避免为陌生单元创建库存.
            if (!this._inventory.TryGet(format, adUnitId, out unit))
            {
                AdsLog.Warn($"忽略 {callbackName}：未找到库存, format={format}, adUnitId={adUnitId}.");
                return false;
            }

            // 单元存在时还要核对状态. 例如库存已经 Ready 时收到失败回调, 不能把可展示的广告释放掉.
            if (unit.State != AdUnitInventoryState.Loading || unit.LoadContext == null)
            {
                AdsLog.Warn($"忽略 {callbackName}：库存状态为 {unit.State}, format={format}, adUnitId={adUnitId}.");
                return false;
            }

            // 能回传 ID 的平台禁止降级匹配, 防止旧请求误清理同一单元的新请求.
            if ((this._loader is IAdRequestLoader || loadId != null) && unit.LoadContext.LoadId != loadId)
            {
                AdsLog.Warn($"忽略 {callbackName}, format={format}, id={adUnitId}, 请求标识不匹配, 保留当前加载.");
                return false;
            }

            return true;
        }
    }
}
