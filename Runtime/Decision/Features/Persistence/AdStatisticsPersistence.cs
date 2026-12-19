using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Storage.Statistics;

namespace LSFramework.Ads.Decision.Features.Persistence
{
    /// <summary>按格式合并变更, 写盘期间不持有统计锁.</summary>
    internal sealed class AdStatisticsPersistence : IDisposable
    {
        private readonly IAdStatisticsStore _store; // 外部存储实现.
        private readonly Func<AdFormat, AdStatisticsSnapshot> _capture; // 获取最新独立副本.
        private readonly HashSet<AdFormat> _dirty = new HashSet<AdFormat>(); // 待写格式和调度锁.
        private readonly object _writer = new object(); // 串行化后台写入和退出保存.
        private readonly Timer _timer; // 首次变更后合并同一批事件.
        private bool _scheduled; // 是否已有待执行任务.

        /// <summary>初始化一次性后台计时器.</summary>
        /// <param name="store">摘要存储.</param>
        /// <param name="capture">需要写盘时调用的快照方法.</param>
        internal AdStatisticsPersistence(IAdStatisticsStore store, Func<AdFormat, AdStatisticsSnapshot> capture)
        {
            this._store = store;
            this._capture = capture;
            this._timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>启动时按格式独立恢复, 文件异常时保留广告能力.</summary>
        /// <param name="format">待恢复的格式.</param>
        /// <returns>有效摘要或新建的空摘要.</returns>
        internal AdStatisticsSnapshot Restore(AdFormat format)
        {
            try
            {
                var state = this._store.Load(format);
                if (state == null)
                    return new AdStatisticsSnapshot { Format = format };
                if (!state.Valid(format))
                    throw new InvalidDataException("统计格式、版本或字段不匹配.");
                return state;
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"恢复本地统计失败, format={format}, 使用空摘要. {exception}");
                // 历史损坏时标记频次未知, 由统计入口隔离旧额度和真正的首次安装.
                return new AdStatisticsSnapshot { Format = format, Probe = null };
            }
        }

        /// <summary>短时间内的回调共用一个保存任务, 持续收到事件也不延后首次写入.</summary>
        /// <param name="format">已变更格式.</param>
        internal void Schedule(AdFormat format)
        {
            lock (this._dirty)
            {
                this._dirty.Add(format);
                if (this._scheduled)
                    return;
                this._timer.Change(1000, Timeout.Infinite);
                this._scheduled = true;
            }
        }

        /// <summary>保存本批变更, 失败时保留标记供下一批或退出重试.</summary>
        /// <param name="required">需要在发单前确认保存成功的格式, 常规刷新时为空.</param>
        /// <returns>指定格式没有待保存的失败记录时为真.</returns>
        internal bool Flush(AdFormat? required = null)
        {
            lock (this._writer)
            {
                // 先取走本批标记, 写盘期间到达的事件可以登记下一批.
                AdFormat[] formats;
                lock (this._dirty)
                {
                    if (this._dirty.Count == 0)
                        return true;
                    formats = new AdFormat[this._dirty.Count];
                    this._dirty.CopyTo(formats);
                    this._dirty.Clear();
                    this._scheduled = false;
                }

                // 每个格式独立处理异常, 不在存储不可用时无限重试.
                var saved = true;
                foreach (var format in formats)
                {
                    try
                    {
                        this._store.Save(this._capture(format));
                    }
                    catch (Exception exception)
                    {
                        if (format == required)
                            saved = false;
                        lock (this._dirty)
                            this._dirty.Add(format);
                        AdsLog.Warn($"保存本地统计失败, format={format}, 保留内存数据等待重试. {exception}");
                    }
                }
                return saved;
            }
        }

        /// <summary>停止调度并等待最后一次写入.</summary>
        public void Dispose()
        {
            this._timer.Dispose();
            Flush();
        }
    }
}
