using System.IO;

namespace LSFramework.Ads.Decision.Model
{
    /// <summary>隔离 Unity 资源入口与离线程序集资源, 两者引用同一份模型文件.</summary>
    internal static class EcpmModelAsset
    {
        /// <summary>在初始化线程读取内置资源, 资源缺失时由调用方统一决定回退.</summary>
        /// <returns>包含 GZip 头和校验尾的完整文件内容.</returns>
        internal static byte[] Read()
        {
#if UNITY_5_3_OR_NEWER
            // UPM 包内的 Resources 以相对路径寻址, .bytes 必须按原始字节读取.
            var asset = UnityEngine.Resources.Load<UnityEngine.TextAsset>("AdsManager/model");
            if (asset == null)
                throw new FileNotFoundException("找不到内置资源 AdsManager/model.bytes.");
            return asset.bytes;
#else
            // 测试工程直接使用 SDK 的嵌入资源, 无需训练目录或工作目录约定.
            using var stream = typeof(EcpmModelAsset).Assembly.GetManifestResourceStream("AdsManager.model.bytes");
            if (stream == null)
                throw new FileNotFoundException("找不到内置资源 AdsManager.model.bytes.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
#endif
        }
    }
}
