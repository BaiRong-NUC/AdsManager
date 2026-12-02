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

        /// <summary>配置一组目标和兜底单元. 宿主在同一调度线程上调用路由并将平台回调交给共享预加载器.</summary>
        /// <param name="preloader">发出请求并接收平台回调的预加载器.</param>
        /// <param name="format">两个单元共同使用的广告格式.</param>
        /// <param name="targetAdUnitId">每轮优先请求的单元 ID.</param>
        /// <param name="fallbackAdUnitId">目标加载失败后请求的另一个单元 ID.</param>
        public AdPreloadRouter(AdPreloader preloader, AdFormat format, string targetAdUnitId, string fallbackAdUnitId)
            : this(preloader, new AdUnitRoute(format, targetAdUnitId, fallbackAdUnitId))
        {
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

        /// <summary>业务触发一次预加载. 两档均空闲时先请求目标, 其余情况复用已有库存.</summary>
        /// <returns>发出新的目标请求时返回 true, 已有在途、就绪或占用的库存时返回 false.</returns>
        public bool TryPreload()
        {
            // 普通预加载没有消耗展示库存, 有兜底可用时直接复用.
            return TryPreload(null);
        }

        /// <summary>根据刚结束的展示和当前兜底库存, 决定是否重新请求目标档.</summary>
        /// <param name="closedAdUnitId">刚刚关闭的广告单元 ID, 普通预加载传 null.</param>
        /// <returns>发出新的目标请求时返回 true, 复用已有库存或在途请求时返回 false.</returns>
        internal bool TryPreload(string closedAdUnitId)
        {
            // 兜底空闲时照常加载目标. 刚用掉目标且兜底已就绪时也允许补目标, 供下次展示优先选用.
            var fallbackState = this._preloader.GetUnitState(this._route.Format, this._route.FallbackAdUnitId);
            
            // 是否需要补目标
            var refillTarget = closedAdUnitId == this._route.TargetAdUnitId && fallbackState == AdUnitInventoryState.Ready;
            if (fallbackState != AdUnitInventoryState.Idle && !refillTarget)
            {
                return false;
            }

            // 目标单元的去重由库存负责. 只有这次真正发出了目标请求, 后续失败才归本路由处理.
            return this._preloader.TryPreload(this._route.Format, this._route.TargetAdUnitId, PreloadFallback);
        }

        /// <summary>目标请求明确失败后尝试加载兜底. 兜底沿用单单元预加载, 失败即结束本轮.</summary>
        private void PreloadFallback()
        {
            // 若其他请求已占用兜底库存, 预加载器会直接复用它. 此处无需再发请求或安排重试.
            this._preloader.TryPreload(this._route.Format, this._route.FallbackAdUnitId);
        }
    }
}
