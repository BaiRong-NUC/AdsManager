using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Routing;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Inventory
{
    /// <summary>在预加载和平台回调所在的调度线程上, 为一次展示请求占用同格式的一条可用广告.</summary>
    public sealed class AdShowReservation
    {
        private readonly AdInventory _inventory;
        private readonly AdUnitRoute _route;
        // _isReady: 调用方负责广告平台查询就绪状态的回调函数
        private readonly Func<AdFormat, string, bool> _isReady;

        internal AdPreloadRouter PreloadRouter { get; }

        /// <summary>为业务入口绑定广告格式、共享库存和平台的实时就绪查询.</summary>
        /// <param name="inventory">预加载器写入加载结果的库存.</param>
        /// <param name="route">与预加载共用的目标和兜底配置.</param>
        /// <param name="isReady">按格式和 ID 查询 SDK 是否持有可展示广告, 仅在库存就绪时调用.</param>
        /// <param name="preloadRouter">创建此入口的路由, 广告关闭后由它准备下一轮库存.</param>
        internal AdShowReservation(
            AdInventory inventory,
            AdUnitRoute route,
            Func<AdFormat, string, bool> isReady,
            AdPreloadRouter preloadRouter)
        {
            // 在创建展示入口时检查依赖, 收到请求后即可按该配置申请占用.
            this._inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            this._route = route ?? throw new ArgumentNullException(nameof(route));
            this._isReady = isReady ?? throw new ArgumentNullException(nameof(isReady));
            PreloadRouter = preloadRouter;
        }

        /// <summary>为本次展示从高到低占用首个可用单元.</summary>
        /// <param name="adUnitId">成功时为实际占用的单元 ID, 各档均不可用时为 null.</param>
        /// <returns>有单元从 Ready 转为 Reserved 时返回 true.</returns>
        public bool TryReserveForShow(out string adUnitId)
        {
            // 只需要 ID 的调用方和完整展示流程共用同一次选档和占用逻辑.
            var reserved = TryReserveUnitForShow(out var unit);
            adUnitId = unit?.AdUnitId;
            return reserved;
        }

        /// <summary>为展示流程交付实际占用的库存, 供平台回调释放同一实例.</summary>
        /// <param name="unit">本次占用的单元, 无可用库存时为 null.</param>
        /// <returns>已取得目标或兜底的展示占用权时返回 true.</returns>
        internal bool TryReserveUnitForShow(out AdUnitInventory unit)
        {
            // 从高档往基准档复核 SDK 库存, 首个可用单元即供本次展示使用.
            var ids = this._route.AdUnitIds;
            for (var level = ids.Count - 1; level >= 0; level--)
            {
                if (TryReserveUnit(ids[level], out unit))
                {
                    return true;
                }
            }

            unit = null;
            return false;
        }

        /// <summary>复核指定单元的平台状态, 仅在库存仍允许占用时交付 ID.</summary>
        /// <param name="candidateId">本次检查的候选单元 ID.</param>
        /// <param name="reservedUnit">成功时为已占用的库存实例, 失败时为 null.</param>
        /// <returns>取得该单元的展示占用权时返回 true.</returns>
        private bool TryReserveUnit(string candidateId, out AdUnitInventory reservedUnit)
        {
            // 只对已登记且就绪的库存查询平台状态, 跳过空闲、在途和已占用的单元.
            reservedUnit = null;
            var format = this._route.Format;
            if (!this._inventory.TryGet(format, candidateId, out var unit) || unit.State != AdUnitInventoryState.Ready)
            {
                return false;
            }

            // 平台明确报告无广告时释放过期库存, 使后续预加载可以补货. 查询异常时保留库存以便下次复核.
            try
            {
                if (!this._isReady(format, candidateId))
                {
                    unit.MarkUnavailable();
                    return false;
                }
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"展示前查询平台就绪状态失败, format={format}, adUnitId={candidateId}, 本次跳过该单元. {exception}");
                return false;
            }

            // 查询返回后再通过状态机取得占用权, 避免交付已被同步回调占用的单元. Ready->Reserved
            if (!unit.TryReserve())
            {
                return false;
            }

            // 占用成功后交付同一库存, 展示时读取其格式和 ID, 结束时释放它.
            reservedUnit = unit;
            return true;
        }
    }
}
