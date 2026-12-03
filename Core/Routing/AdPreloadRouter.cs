using System;
using LSFramework.Ads.Configuration;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Routing
{
    /// <summary>为一种广告格式安排启动预加载、业务选档及目标失败后的基准档请求.</summary>
    public sealed class AdPreloadRouter
    {
        private readonly AdPreloader _preloader;
        private readonly AdUnitRoute _route;
        private bool _startupPreloadStarted;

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

        /// <summary>SDK 首次就绪时按配置安排本格式的首轮加载.</summary>
        internal void PreloadOnStartup()
        {
            // 平台可能同步回调. 先标记已启动, 后续就绪通知不能重开本轮.
            if (this._startupPreloadStarted)
            {
                return;
            }

            this._startupPreloadStarted = true;

            // 双档分别按 ID 取得库存, 基准在途时仍可请求最高档. 单档只走下面的最高档请求.
            var highest = this._route.HighestLevel;
            if (this._route.StartupMode == AdStartupPreloadMode.BaseAndHighest && highest > 0)
            {
                PreloadStartupLevel(0);
            }

            PreloadStartupLevel(highest);
        }

        /// <summary>独立启动一个档位, 某个单元同步抛错后其余首轮请求仍可继续.</summary>
        /// <param name="level">已由路由选定的档位下标.</param>
        private void PreloadStartupLevel(int level)
        {
            try
            {
                TryPreloadLevel(level);
            }
            catch (Exception exception)
            {
                // 预加载器已释放失败单元, 此次启动继续处理其他单元, 之后业务可再次预加载.
                AdsLog.Warn($"首轮预加载中断, format={this._route.Format}, adUnitId={this._route.AdUnitIds[level]}. {exception}");
            }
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
            var target = level ?? this._route.HighestLevel;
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

            return TryPreloadLevel(target);
        }

        /// <summary>按具体 ID 请求单元, 只有非基准档才绑定失败后的兜底处理.</summary>
        /// <param name="target">已验证范围的目标档位.</param>
        /// <returns>实际向平台发出新的请求时为 true.</returns>
        private bool TryPreloadLevel(int target)
        {
            // 基准档失败即结束本次请求. 高档失败时由同一个预加载器复用或加载基准档.
            var ids = this._route.AdUnitIds;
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
