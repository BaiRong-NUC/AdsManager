using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Tracking;

namespace LSFramework.Ads.Storage.Tracking
{
    /// <summary>单写线程按运行周期和事件发生日写入 JSONL, 主线程只入队和唤醒.</summary>
    public sealed class AdJsonLinesSink : IAdDecisionSnapshotSink, IDisposable
    {
        private const int BatchSize = 20; // 达到此条数提前刷新.
        private const int Capacity = 512; // 写入受阻时限制内存队列.
        private const long MaxBytes = 5 * 1024 * 1024; // 所有自有分卷合计上限.
        private readonly Queue<AdEvent> _pending = new Queue<AdEvent>(); // 仅在锁内操作的待写队列.
        private readonly string _directory; // 仅管理本目录的自有文件.
        private readonly Thread _writer; // 唯一序列化和写文件的线程.
        private string _volumeName; // 仅后台线程访问, 首次写入新建分卷, 后续批次复用本次运行的文件.
        private bool _closing; // 退出时拒绝新事件并排空队列.
        private bool _flush; // 切入后台时请求尽快落盘.
        private int _dropped; // 队列溢出或写入异常丢弃的数量.
        public int Dropped => Volatile.Read(ref this._dropped); // 供宿主检查样本完整性.

        [DataContract]
        private sealed class Row
        {
            [DataMember] public int SchemaVersion = AdEvent.SchemaVersion; // 与训练出口共用同一版本.
            [DataMember] public string SessionId; // 运行周期.
            [DataMember] public string EventId; // 跨输出端去重键.
            [DataMember] public long Sequence; // 同毫秒事件排序.
            [DataMember] public long TimestampUtc; // 发生时间, UTC 毫秒.
            [DataMember] public string EventType; // 稳定的事件名.
            [DataMember] public string Format; // 广告格式.
            [DataMember] public AdEventData Data; // 业务结果和输入快照.

            /// <summary>把只读事件投影为一条明细, 事件名与顶层广告格式沿用稳定字符串.</summary>
            /// <param name="item">已固定事件顺序和来源的快照.</param>
            internal Row(AdEvent item)
            {
                SessionId = item.SessionId;
                EventId = item.EventId;
                Sequence = item.Sequence;
                TimestampUtc = item.TimestampUtc;
                EventType = item.EventType.ToString();
                Format = item.Format.ToString();
                Data = item.Data;
            }
        }

        /// <summary>按本地文件的相同版本编码一条训练明细, 供接收端直接复用, 不访问磁盘.</summary>
        /// <param name="item">训练接收器收到的原始只读事件, 重传沿用原事件.</param>
        /// <returns>一条不带换行符的 JSON 记录.</returns>
        public static string Serialize(AdEvent item)
        {
            if (item == null)
                throw new ArgumentNullException(nameof(item));

            // 每个调用独立创建序列化器, 不与本地写盘线程共享缓冲.
            using var stream = new MemoryStream();
            var serializer = new DataContractJsonSerializer(typeof(Row));
            serializer.WriteObject(stream, new Row(item));
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }

        /// <summary>创建本地记录器, 首次写入时创建目录.</summary>
        /// <param name="directory">应用私有目录下的 AdsTracking 路径.</param>
        public AdJsonLinesSink(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("缺少事件目录.", nameof(directory));
            this._directory = Path.GetFullPath(directory);
            this._writer = new Thread(WriteLoop) { IsBackground = true, Name = "AdsTracking" };
            this._writer.Start();
        }

        /// <inheritdoc/>
        public void Track(AdEvent adEvent)
        {
            if (adEvent == null)
                throw new ArgumentNullException(nameof(adEvent));
            lock (this._pending)
            {
                if (!this._closing && this._pending.Count < Capacity)
                {
                    this._pending.Enqueue(adEvent);
                    if (this._pending.Count == 1 || this._pending.Count == BatchSize)
                        Monitor.Pulse(this._pending);
                    return;
                }
            }

            // 磁盘阻塞时不能挤占游戏线程或无限增长.
            ReportLoss(1, "队列已满或接收器已关闭");
        }

        /// <summary>唤醒后台线程, 不等待磁盘操作.</summary>
        public void Flush()
        {
            lock (this._pending)
            {
                this._flush = true;
                Monitor.Pulse(this._pending);
            }
        }

        /// <summary>退出时停止接收并等候最后一批写入.</summary>
        public void Dispose()
        {
            lock (this._pending)
            {
                this._closing = true;
                Monitor.Pulse(this._pending);
            }
            if (!this._writer.Join(TimeSpan.FromSeconds(2)))
                AdsLog.Warn("事件落盘等待超时, 后台线程继续写入, 退出时可能缺失末尾样本.");
        }

        /// <summary>首条入队后最多等待 10 秒, 取出整批后再执行磁盘操作.</summary>
        private void WriteLoop()
        {
            while (true)
            {
                AdEvent[] batch;
                lock (this._pending)
                {
                    while (!this._closing && this._pending.Count == 0)
                        Monitor.Wait(this._pending);
                    if (this._pending.Count == 0)
                        return;
                    if (!this._closing && !this._flush && this._pending.Count < BatchSize)
                        Monitor.Wait(this._pending, TimeSpan.FromSeconds(10));
                    batch = this._pending.ToArray();
                    this._pending.Clear();
                    this._flush = false;
                }

                // 同一批可能跨越 UTC 午夜, 按发生日单独追加.
                foreach (var group in batch.GroupBy(item => DateTimeOffset.FromUnixTimeMilliseconds(item.TimestampUtc).UtcDateTime.Date))
                {
                    try
                    {
                        Append(group.Key, group);
                    }
                    catch (Exception exception)
                    {
                        ReportLoss(group.Count(), $"写入失败, directory={this._directory}, {exception}");
                    }
                }
            }
        }

        /// <summary>先序列化完整一行再写入, 遇到上次异常退出留下的残行时另起一行.</summary>
        /// <param name="day">事件发生日.</param>
        /// <param name="batch">按采集顺序排列的同日事件.</param>
        private void Append(DateTime day, IEnumerable<AdEvent> batch)
        {
            var directory = Directory.CreateDirectory(this._directory);
            var prefix = "ads-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-";
            // 仅追加到本次运行创建的同日分卷, 避免把其他运行留下的记录混入本批明细.
            var file = this._volumeName?.StartsWith(prefix, StringComparison.Ordinal) == true
                ? new FileInfo(Path.Combine(this._directory, this._volumeName))
                : null;
            var serializer = new DataContractJsonSerializer(typeof(Row));
            using var buffer = new MemoryStream();
            using var lines = new MemoryStream();
            foreach (var item in batch)
            {
                buffer.SetLength(0);
                serializer.WriteObject(buffer, new Row(item));
                buffer.WriteByte(10);

                // 每卷约 1 MB, 轮转时仅清理本接收器创建的文件.
                if (file == null || (file.Exists ? file.Length : 0) + lines.Length + buffer.Length > MaxBytes / 5)
                {
                    if (lines.Length > 0)
                        WriteVolume(file, lines);
                    var name = prefix + DateTime.UtcNow.Ticks.ToString("D19", CultureInfo.InvariantCulture) + ".jsonl";
                    file = new FileInfo(Path.Combine(this._directory, name));
                }
                buffer.WriteTo(lines);
            }
            if (lines.Length > 0)
                WriteVolume(file, lines);
            this._volumeName = file?.Name;

            // 只保留最近三个 UTC 自然日, 并按最早分卷优先回收空间.
            var files = directory.GetFiles("ads-*.jsonl").Where(Owns).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
            var total = files.Sum(item => item.Length);
            var cutoff = "ads-" + DateTime.UtcNow.Date.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var old in files)
            {
                if (old.FullName == file?.FullName || (total <= MaxBytes && string.CompareOrdinal(old.Name, cutoff) >= 0))
                    continue;
                total -= old.Length;
                old.Delete();
            }
        }

        /// <summary>同批同卷只打开一次文件, 发现上次写入中断的残行时先隔离.</summary>
        /// <param name="file">当前分卷.</param>
        /// <param name="lines">完整事件行的 UTF-8 缓冲.</param>
        private static void WriteVolume(FileInfo file, MemoryStream lines)
        {
            using var stream = file.Open(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != 10)
                {
                    AdsLog.Warn($"发现未完成事件行, file={file.Name}, 从新行继续写入.");
                    stream.WriteByte(10);
                }
            }

            // 本批次只追加完整的行, 清空缓冲后再进入下一分卷.
            lines.WriteTo(stream);
            lines.SetLength(0);
        }

        /// <summary>只识别固定日期和 19 位时间戳组成的自有分卷.</summary>
        /// <param name="file">待检查文件.</param>
        /// <returns>允许追加或轮转时返回 true.</returns>
        private static bool Owns(FileInfo file)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(file.Name, @"^ads-[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{19}\.jsonl$");
        }

        /// <summary>累计丢弃数量, 首次以及每跨过一百条时告警.</summary>
        /// <param name="count">本批丢弃数.</param>
        /// <param name="detail">异常或队列状态.</param>
        private void ReportLoss(int count, string detail)
        {
            var total = Interlocked.Add(ref this._dropped, count);
            if (total == count || total / 100 != (total - count) / 100)
                AdsLog.Warn($"事件记录不完整, dropped={total}, {detail}.");
        }
    }
}
