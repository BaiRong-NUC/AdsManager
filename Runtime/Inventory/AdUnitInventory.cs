using System;
using LSFramework.Ads.Inventory.Maintenance;
using LSFramework.Ads.Inventory.Loading;

namespace LSFramework.Ads.Inventory
{
    /// <summary>单个全屏广告单元从预加载到被一次展示消耗的库存状态.</summary>
    public enum AdUnitInventoryState
    {
        Idle, // 空闲
        Loading, // 加载中
        Ready, // 就绪
        Reserved // 已占用
    }

    /// <summary>
    /// 记录一个广告格式下一个 Ad Unit 的库存. 调用方在同一调度线程上处理请求和 SDK 回调,
    /// 并按格式和单元 ID 将回调交给对应实例.
    /// </summary>
    public sealed class AdUnitInventory
    {
        public AdFormat Format { get; private set; } // 当前单元所属的广告格式.
        public string AdUnitId { get; private set; } // 平台回调匹配库存时使用的单元 ID.
        public AdUnitInventoryState State { get; private set; } // 当前加载、就绪或占用状态.
        internal AdLoadRetry Retry { get; } = new AdLoadRetry(); // 本单元独享的退避记录, 等待期间库存仍为 Idle.
        internal int ConsecutiveFailures { get; private set; } // 按单元累计, 与退避上限和换档无关.
        internal AdExpiration Expiration { get; } = new AdExpiration(); // 本单元的有效性检查与失效补货任务.
        internal bool CanRequest => State == AdUnitInventoryState.Idle && !Retry.Blocked && !Expiration.Pending; // 候选须同时排除已排队的补货.
        internal AdLoadContext LoadContext { get; set; } // 在途、就绪或已占用库存的原始加载来源.
        internal Action<AdLoadResult> LoadCompleted { get; set; } // 仅在途请求持有的结果通知.

        /// <summary>为指定广告单元创建一份空闲库存.</summary>
        /// <param name="format">该单元配置的全屏广告格式.</param>
        /// <param name="adUnitId">加载请求和 SDK 回调使用的广告单元 ID.</param>
        public AdUnitInventory(AdFormat format, string adUnitId)
        {
            if (string.IsNullOrWhiteSpace(adUnitId))
            {
                throw new ArgumentException("广告单元 ID 不能为空.", nameof(adUnitId));
            }

            Format = format;
            AdUnitId = adUnitId;
            State = AdUnitInventoryState.Idle;
        }

        /// <summary>在发出 SDK 加载请求前占用加载资格, 合并对同一单元的重复预加载.</summary>
        /// <returns>从空闲进入加载中时返回 true, 调用方此时可以发出一次加载请求.</returns>
        public bool TryBeginLoad()
        {
            return !Retry.Blocked && TryTransition(AdUnitInventoryState.Idle, AdUnitInventoryState.Loading);
        }

        /// <summary>发单前的策略登记被拒时撤回加载权, 未调用平台不增加失败计数.</summary>
        internal void CancelBeforeLoad()
        {
            if (LoadContext == null)
                TryTransition(AdUnitInventoryState.Loading, AdUnitInventoryState.Idle);
        }

        /// <summary>收到本单元的加载成功回调时标记就绪. 重复回调不会恢复已占用的广告.</summary>
        public void MarkLoaded()
        {
            // 只有真实在途请求成功才清除连续失败记录.
            if (TryTransition(AdUnitInventoryState.Loading, AdUnitInventoryState.Ready))
            {
                ConsecutiveFailures = 0;
                Retry.Reset();
            }
        }

        /// <summary>本单元的加载请求确定失败时恢复空闲. 业务等待超时时, 请求仍在途, 应保留加载状态.</summary>
        public void MarkLoadFailed()
        {
            if (TryTransition(AdUnitInventoryState.Loading, AdUnitInventoryState.Idle) && ConsecutiveFailures < int.MaxValue)
                ConsecutiveFailures++;
        }

        /// <summary>用来处理广告已经加载完毕,但是之后广告过期的情况.</summary>
        internal void MarkUnavailable()
        {
            // 仅撤销就绪标记, 保留查询期间可能已被其他展示取得的占用权.
            TryTransition(AdUnitInventoryState.Ready, AdUnitInventoryState.Idle);
        }

        /// <summary>调用方复核平台就绪后, 为本次展示占用该单元, 防止后续展示请求重复取用.</summary>
        /// <returns>本次成功占用返回 true, 库存未就绪或已被占用时返回 false.</returns>
        public bool TryReserve()
        {
            return TryTransition(AdUnitInventoryState.Ready, AdUnitInventoryState.Reserved);
        }

        /// <summary>本次展示关闭或展示失败时释放已占用的单元, 使后续预加载可以补货.</summary>
        public void ReleaseAfterShow()
        {
            TryTransition(AdUnitInventoryState.Reserved, AdUnitInventoryState.Idle);
        }

        /// <summary>检查转换的起始状态, 忽略与当前库存状态不匹配的操作.</summary>
        /// <param name="expected">允许此次操作的起始状态.</param>
        /// <param name="next">此次操作成功后的状态.</param>
        /// <returns>状态发生转换时返回 true.</returns>
        private bool TryTransition(AdUnitInventoryState expected, AdUnitInventoryState next)
        {
            if (State != expected)
            {
                return false;
            }

            // 成功、失败或发单异常都会结束原请求, 后续同 ID 加载不能继承它的结果回调.
            if (expected == AdUnitInventoryState.Loading)
            {
                LoadCompleted = null;
            }

            // 离开就绪状态时撤销复核, 手动抢先发单时撤销排队中的补货.
            if (expected == AdUnitInventoryState.Ready || next == AdUnitInventoryState.Loading)
                Expiration.Cancel();

            // 占用期间保留原始来源, 失败、过期或展示结束后由原回调持有快照.
            if (next == AdUnitInventoryState.Idle)
                LoadContext = null;

            State = next;
            return true;
        }
    }
}
