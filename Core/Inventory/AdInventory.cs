using System.Collections.Generic;
using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Inventory
{
    /// <summary>按广告格式和 Ad Unit ID 保存库存, 供同一调度线程上的预加载流程和 SDK 回调共用.</summary>
    public sealed class AdInventory
    {
        private readonly Dictionary<(AdFormat Format, string AdUnitId), AdUnitInventory> _units =
            new Dictionary<(AdFormat Format, string AdUnitId), AdUnitInventory>();

        /// <summary>准备预加载时取得该单元的库存. 首次创建的库存为空闲状态, 由调用方通过 TryBeginLoad 判断能否发出请求.</summary>
        /// <param name="format">准备加载的广告格式.</param>
        /// <param name="adUnitId">配置的广告单元 ID, 区分大小写.</param>
        /// <returns>同一格式和 ID 对应的唯一库存实例.</returns>
        public AdUnitInventory GetOrCreate(AdFormat format, string adUnitId)
        {
            // 同一 ID 可能用于不同格式. 两项都匹配时复用原实例, 让预加载和回调操作同一份状态.
            var key = (format, adUnitId);
            if (this._units.TryGetValue(key, out var inventory))
            {
                return inventory;
            }

            // 首次预加载才登记空闲库存. 后续 SDK 回调通过 TryGet 找回这个实例.
            inventory = new AdUnitInventory(format, adUnitId);
            this._units.Add(key, inventory);
            return inventory;
        }

        /// <summary>收到 SDK 回调时查找已登记的库存, 供调用方更新该单元的加载状态.</summary>
        /// <param name="format">SDK 回调所属的广告格式.</param>
        /// <param name="adUnitId">SDK 回传的广告单元 ID.</param>
        /// <param name="inventory">命中时为原库存实例, 未命中时为 null.</param>
        /// <returns>找到库存时返回 true, 遇到未登记的格式与 ID 组合时返回 false.</returns>
        public bool TryGet(AdFormat format, string adUnitId, out AdUnitInventory inventory)
        {
            return this._units.TryGetValue((format, adUnitId), out inventory);
        }
    }
}
