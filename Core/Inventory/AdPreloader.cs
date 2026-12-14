using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Inventory
{
    /// <summary>协调单个广告单元的预加载. 宿主须在同一调度线程上发起请求并转交平台回调.</summary>
    public sealed class AdPreloader
    {
        private readonly AdInventory _inventory; // 预加载与展示共用的单元库存.
        private readonly IAdLoader _loader; // 向平台发出加载请求的接口.

        internal AdInventory Inventory => this._inventory;

        /// <summary>将预加载流程连接到共享库存和平台加载接口.</summary>
        /// <param name="inventory">供预加载、展示和平台回调共用的库存.</param>
        /// <param name="loader">负责发出加载请求的平台适配器.</param>
        public AdPreloader(AdInventory inventory, IAdLoader loader)
        {
            this._inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            this._loader = loader ?? throw new ArgumentNullException(nameof(loader));
        }

        /// <summary>仅在库存空闲时发起预加载, 避免重复请求正在加载、已就绪或已占用的单元.</summary>
        /// <param name="format">要预加载的广告格式.</param>
        /// <param name="adUnitId">要预加载的广告单元 ID.</param>
        /// <returns>本次已向平台发出请求时返回 true, 库存状态阻止此次请求时返回 false.</returns>
        public bool TryPreload(AdFormat format, string adUnitId)
        {
            // 单独请求一个单元时, 平台报告失败后只释放库存.
            return TryPreload(format, adUnitId, null);
        }

        /// <summary>发起单元预加载, 并为此次实际发出的请求登记失败处理.</summary>
        /// <param name="format">要预加载的广告格式.</param>
        /// <param name="adUnitId">要预加载的广告单元 ID.</param>
        /// <param name="completed">结束后报告成功或失败及原因, 仅对本次受理的请求调用.</param>
        /// <returns>本次已向平台发出请求时返回 true, 已有库存阻止请求时返回 false.</returns>
        internal bool TryPreload(AdFormat format, string adUnitId, Action<bool, string> completed)
        {
            // 先在共享库存中取得加载资格. 同一单元再次进入这里时会看到已有状态, 避免多发平台请求.
            var unit = this._inventory.GetOrCreate(format, adUnitId);
            if (!unit.TryBeginLoad())
            {
                return false;
            }

            // 只为实际取得加载资格的请求登记策略和来源, 且先于平台可能同步返回的结果.
            unit.LoadCompleted = completed;

            // 调用平台前单元已进入 Loading, 即使适配器在 Load 内同步回调, 也能找到这次在途请求.
            try
            {
                this._loader.Load(unit.Format, unit.AdUnitId);
            }
            catch (Exception exception)
            {
                // 请求未能发出, 无平台回调可等待. 恢复库存后交由调用方处理原异常.
                if (unit.State == AdUnitInventoryState.Loading && unit.LoadCompleted == completed)
                {
                    unit.MarkLoadFailed();
                    completed?.Invoke(false, exception.Message);
                }
                AdsLog.Error($"预加载请求未能发出, format={format}, adUnitId={adUnitId}, 库存状态={unit.State}. {exception}");
                throw;
            }

            return true;
        }

        /// <summary>将成功回调交给已登记的单元, 由库存判断是否仍在等待加载结果.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        public void OnAdLoaded(AdFormat format, string adUnitId)
        {
            if (TryGetLoadingUnit(format, adUnitId, nameof(OnAdLoaded), out var unit))
            {
                // 成功后关闭本次请求的失败处理, 此单元后续再次加载时会使用当时的策略.
                var completed = unit.LoadCompleted;
                unit.MarkLoaded();
                completed?.Invoke(true, null);
            }
        }

        /// <summary>平台明确报告加载失败时释放对应的在途请求. 业务等待超时仍需等待平台结果.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="reason">平台回传的失败原因.</param>
        /// <param name="canRetry">配置错误等不可恢复的失败传入 false.</param>
        public void OnAdLoadFailed(AdFormat format, string adUnitId, string reason = null, bool canRetry = true)
        {
            // 迟到或归属不明的失败回调不能释放库存, 也不能触发策略.
            if (!TryGetLoadingUnit(format, adUnitId, nameof(OnAdLoadFailed), out var unit))
            {
                return;
            }

            // 取出本次失败处理, 再释放库存并清除其绑定, 这样同步发起下一次加载也不会重复执行旧策略.
            var completed = unit.LoadCompleted;
            unit.MarkLoadFailed();
            // 先封锁无效单元, 避免结果通知同步触发新一轮加载.
            if (!canRetry)
            {
                unit.Retry.Disable();
                AdsLog.Error($"平台拒绝加载, format={format}, id={adUnitId}, 本次运行停止请求. {reason}");
            }
            else
            {
                AdsLog.Warn($"平台报告加载失败, format={format}, adUnitId={adUnitId}, 库存已恢复空闲.");
            }

            completed?.Invoke(false, reason);
        }

        /// <summary>按平台回调查找在途请求, 记录并忽略无法与在途请求对应的回调.</summary>
        /// <param name="format">回调所属的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="callbackName">用于日志定位的回调名称.</param>
        /// <param name="unit">查找到的库存, 仅在返回 true 时可用于处理本次回调.</param>
        /// <returns>指定单元正在等待加载结果时返回 true.</returns>
        private bool TryGetLoadingUnit(AdFormat format, string adUnitId, string callbackName, out AdUnitInventory unit)
        {
            // 回调只能更新原请求登记的库存. 格式或 ID 对不上时记录回调信息, 避免为陌生单元创建库存.
            if (!this._inventory.TryGet(format, adUnitId, out unit))
            {
                AdsLog.Warn($"忽略 {callbackName}：未找到库存, format={format}, adUnitId={adUnitId}.");
                return false;
            }

            // 单元存在时还要核对状态. 例如库存已经 Ready 时收到失败回调, 不能把可展示的广告释放掉.
            if (unit.State != AdUnitInventoryState.Loading)
            {
                AdsLog.Warn($"忽略 {callbackName}：库存状态为 {unit.State}, format={format}, adUnitId={adUnitId}.");
                return false;
            }

            return true;
        }
    }
}
