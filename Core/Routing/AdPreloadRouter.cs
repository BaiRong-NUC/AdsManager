using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;

namespace LSFramework.Ads.Routing
{
    /// <summary>按配置为一种广告格式先加载目标单元, 仅在平台明确报告本次目标请求失败时加载兜底单元.</summary>
    public sealed class AdPreloadRouter
    {
        private readonly AdPreloader _preloader;
        private readonly AdFormat _format;
        private readonly string _targetAdUnitId;
        private readonly string _fallbackAdUnitId;

        /// <summary>配置一组目标和兜底单元. 宿主在同一调度线程上调用路由并将平台回调交给共享预加载器.</summary>
        /// <param name="preloader">发出请求并接收平台回调的预加载器.</param>
        /// <param name="format">两个单元共同使用的广告格式.</param>
        /// <param name="targetAdUnitId">每轮优先请求的单元 ID.</param>
        /// <param name="fallbackAdUnitId">目标加载失败后请求的另一个单元 ID.</param>
        public AdPreloadRouter(AdPreloader preloader, AdFormat format, string targetAdUnitId, string fallbackAdUnitId)
        {
            // 配置时校验两个 ID, 避免等到目标失败后才发现兜底不可用或重复请求同一单元.
            if (string.IsNullOrWhiteSpace(targetAdUnitId))
            {
                throw new ArgumentException("目标广告单元 ID 不能为空.", nameof(targetAdUnitId));
            }

            if (string.IsNullOrWhiteSpace(fallbackAdUnitId) || fallbackAdUnitId == targetAdUnitId)
            {
                throw new ArgumentException("兜底广告单元 ID 须非空且与目标不同.", nameof(fallbackAdUnitId));
            }

            // 保留本格式的配置. 请求与回调均复用同一个预加载器持有的库存.
            this._preloader = preloader ?? throw new ArgumentNullException(nameof(preloader));
            this._format = format;
            this._targetAdUnitId = targetAdUnitId;
            this._fallbackAdUnitId = fallbackAdUnitId;
        }

        /// <summary>业务触发一次预加载. 两档均空闲时先请求目标, 其余情况复用已有库存.</summary>
        /// <returns>发出新的目标请求时返回 true, 已有在途、就绪或占用的库存时返回 false.</returns>
        public bool TryPreload()
        {
            // 已经切到兜底时, 重复调用应等待或复用兜底, 避免重新启动一轮目标加载.
            if (!this._preloader.IsUnitIdle(this._format, this._fallbackAdUnitId))
            {
                return false;
            }

            // 目标单元的去重由库存负责. 只有这次真正发出了目标请求, 后续失败才归本路由处理.
            return this._preloader.TryPreload(this._format, this._targetAdUnitId, PreloadFallback);
        }

        /// <summary>目标请求明确失败后尝试加载兜底. 兜底沿用单单元预加载, 失败即结束本轮.</summary>
        private void PreloadFallback()
        {
            // 若其他请求已占用兜底库存, 预加载器会直接复用它. 此处无需再发请求或安排重试.
            this._preloader.TryPreload(this._format, this._fallbackAdUnitId);
        }
    }
}
