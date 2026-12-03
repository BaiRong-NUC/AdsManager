#if !UNITY_5_3_OR_NEWER
using System;
#endif
using System.IO;
using System.Runtime.Serialization.Json;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Adapters.Runtime.Decision
{
    /// <summary>为本机模型采集非唯一设备信息, 按格式原子保存最近的真实历史.</summary>
    public sealed class AdDecisionRuntime : IAdDecisionRuntime
    {
        private readonly string _directory;
        public string Device { get; }

        /// <summary>在宿主线程采集设备信息, 并使用应用私有数据目录.</summary>
        /// <param name="directory">可指定应用隔离的数据目录, 默认使用宿主私有路径.</param>
        public AdDecisionRuntime(string directory = null)
        {
#if UNITY_5_3_OR_NEWER
            Device = $"{UnityEngine.Application.platform}/{UnityEngine.SystemInfo.operatingSystem}/{UnityEngine.SystemInfo.deviceModel}";
            this._directory = directory ?? Path.Combine(UnityEngine.Application.persistentDataPath, "AdsDecision");
#else
            Device = $"{Environment.OSVersion.Platform}/{Environment.OSVersion.Version}/{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}";
            this._directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdsManager", "Decision");
#endif
        }

        /// <inheritdoc/>
        public AdDecisionHistory Read(AdFormat format)
        {
            // 缺少记录表示首次运行, 核心将采用冷启动规则.
            var path = Path.Combine(this._directory, format + ".json");
            if (!File.Exists(path))
            {
                return null;
            }

            // 使用普通 C# 快照, 避免持久化 Unity 或 MAX 的对象.
            using var stream = File.OpenRead(path);
            return (AdDecisionHistory)new DataContractJsonSerializer(typeof(AdDecisionHistory)).ReadObject(stream);
        }

        /// <inheritdoc/>
        public void Save(AdFormat format, AdDecisionHistory history)
        {
            // 同一宿主线程串行写入同格式文件. 完整写出后再替换上次成功保存的快照.
            Directory.CreateDirectory(this._directory);
            var path = Path.Combine(this._directory, format + ".json");
            var temporary = path + ".tmp";
            using (var stream = File.Create(temporary))
            {
                new DataContractJsonSerializer(typeof(AdDecisionHistory)).WriteObject(stream, history);
            }

            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
    }
}
