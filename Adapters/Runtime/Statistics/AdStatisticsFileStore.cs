using System;
using System.IO;
using System.Runtime.Serialization.Json;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Contracts.Statistics;
using LSFramework.Ads.Decision.Features;

namespace LSFramework.Ads.Adapters.Runtime.Statistics
{
    /// <summary>统计摘要独立于事件明细和决策历史, 文件错误交给持久化层隔离.</summary>
    public sealed class AdStatisticsFileStore : IAdStatisticsStore
    {
        private readonly string _directory; // 宿主传入的统计专用目录.

        /// <summary>绑定启动时取得的目录, 后台线程不访问 Unity API.</summary>
        /// <param name="directory">统计文件目录.</param>
        public AdStatisticsFileStore(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("统计目录不能为空.", nameof(directory));
            this._directory = directory;
        }

        /// <summary>从上次完整写入的文件恢复.</summary>
        /// <param name="format">要恢复的格式.</param>
        /// <returns>历史摘要, 首次运行时为空.</returns>
        public AdStatisticsSnapshot Load(AdFormat format)
        {
            var path = Path.Combine(this._directory, format + ".json");
            if (!File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            var serializer = new DataContractJsonSerializer(typeof(AdStatisticsSnapshot));
            return (AdStatisticsSnapshot)serializer.ReadObject(stream);
        }

        /// <summary>先写同目录临时文件, 写完后再替换正式摘要.</summary>
        /// <param name="snapshot">包含关联键的完整格式摘要.</param>
        public void Save(AdStatisticsSnapshot snapshot)
        {
            // 写入中断时保留原有正式文件.
            Directory.CreateDirectory(this._directory);
            var path = Path.Combine(this._directory, snapshot.Format + ".json");
            var temporary = path + ".tmp";
            using (var stream = File.Create(temporary))
            {
                var serializer = new DataContractJsonSerializer(typeof(AdStatisticsSnapshot));
                serializer.WriteObject(stream, snapshot);
            }

            // 首次写入没有可替换的旧文件.
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
    }
}
