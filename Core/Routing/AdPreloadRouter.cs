using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;

namespace LSFramework.Ads.Routing
{
    /// <summary>按配置为一种广告格式先加载目标单元, 仅在平台明确报告本次目标请求失败时加载兜底单元.</summary>
    public sealed class AdPreloadRouter
    {
        private readonly AdPreloader _preloader;
        private readonly AdUnitRoute _route;

        /// <summary>为该路由创建展示入口, 展示与关闭后的预加载共用同一份库存和选档配置.</summary>
        /// <param name="isReady">按格式和单元 ID 查询平台是否仍持有广告.</param>
        /// <returns>绑定到当前路由的展示占用入口.</returns>
        public AdShowReservation CreateShowReservation(Func<AdFormat, string, bool> isReady)
        {
            // 统一从预加载器取得库存, 避免展示释放的单元与下一轮加载检查的单元不一致.
            return new AdShowReservation(this._preloader.Inventory, this._route, isReady, this);
        }

        /// <summary>使用与展示占用共用的单元配置创建预加载路由.</summary>
        /// <param name="preloader">发出请求并接收回调的预加载器.</param>
        /// <param name="route">本格式的目标和兜底配置.</param>
        public AdPreloadRouter(AdPreloader preloader, AdUnitRoute route)
        {
            // 保存共享配置和预加载入口, 后续目标失败回调使用同一路由中的兜底 ID.
            this._preloader = preloader ?? throw new ArgumentNullException(nameof(preloader));
            this._route = route ?? throw new ArgumentNullException(nameof(route));
        }

        /// <summary>请求指定档位, 高于基准的目标失败时直接回到基准档.</summary>
        /// <param name="level">目标档位, null 表示最高档.</param>
        /// <returns>实际发出加载请求时为 true.</returns>
        public bool TryPreload(int? level = null)
        {
            return TryPreload(level, null);
        }

        /// <summary>展示结束后按默认目标档补货.</summary>
        /// <param name="closedAdUnitId">刚消耗的单元 ID.</param>
        internal void Refill(string closedAdUnitId)
        {
            TryPreload(null, closedAdUnitId);
        }

        /// <summary>复用本格式的库存或在途请求, 否则加载目标档.</summary>
        /// <param name="level">目标档位, null 表示最高档.</param>
        /// <param name="closedAdUnitId">刚消耗的单元 ID, 普通请求传 null.</param>
        /// <returns>发出新的目标请求时为 true.</returns>
        private bool TryPreload(int? level, string closedAdUnitId)
        {
            // 按本格式的档数验证下标. 单档配置的默认目标就是基准档.
            var ids = this._route.AdUnitIds;
            var target = level ?? (ids.Count - 1);
            if (target < 0 || target >= ids.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(level), level, "目标档位超出配置范围.");
            }
    
            // 普通请求复用任一档的库存. 刚消耗目标时允许保留低档就绪库存并补目标.
            // 检查的是同一种广告格式下，各档有没有正在加载或可用的广告。目的是避免业务层多次调用预加载时，重复向 SDK 发请求
            foreach (var id in ids)
            {
                var state = this._preloader.GetUnitState(this._route.Format, id);
                var canRefill = state == AdUnitInventoryState.Ready && closedAdUnitId == ids[target] && id != closedAdUnitId;
                if (state != AdUnitInventoryState.Idle && !canRefill)
                {
                    return false;
                }
            }

            // 基准档失败即结束本轮, 不会对同一单元重复请求.
            if (target == 0)
            {
                return this._preloader.TryPreload(this._route.Format, ids[0]);
            }

            return this._preloader.TryPreload(this._route.Format, ids[target], PreloadBase);
        }

        /// <summary>目标加载失败时尝试加载基准档.</summary>
        private void PreloadBase()
        {
            this._preloader.TryPreload(this._route.Format, this._route.AdUnitIds[0]);
        }
    }
}
