#if UNITY_EDITOR && UNITY_ANDROID
using System.IO;
using System.Xml.Linq;
using UnityEditor.Android;
using UnityEngine;

/// <summary>只在隔离工程生成的 launcher 主清单上移除联网权限及厂商自动初始化入口.</summary>
public sealed class OfflineDeviceManifest : IPostGenerateGradleAndroidProject
{
    public int callbackOrder => int.MaxValue;

    /// <summary>使用高优先级清单移除依赖库合入的权限和启动组件.</summary>
    /// <param name="path">Unity 生成的 unityLibrary 目录.</param>
    public void OnPostGenerateGradleAndroidProject(string path)
    {
        // 拒绝在常规开发包或其他宿主中修改权限.
        if (Application.identifier != "com.pixel.ants.colony.placementqa")
            throw new InvalidDataException("隔离回放的 Android 包名不符.");

        // EDM4U 把独立工程路径直接拼到 file URI. 将 C# 目录中的井号编码, 防止 Gradle 截断本地仓库路径.
        var settings = Path.Combine(path, "..", "settings.gradle");
        var directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace(Path.DirectorySeparatorChar, '/');
        if (directory.Contains('#'))
        {
            var original = "file:///" + directory;
            var gradle = File.ReadAllText(settings);
            File.WriteAllText(settings, gradle.Replace(original, original.Replace("#", "%23")));
        }

        // 直接写入最终合并时优先级最高的 launcher, 使各渠道声明的联网权限一并失效.
        var file = Path.Combine(path, "..", "launcher", "src", "main", "AndroidManifest.xml");
        var document = XDocument.Load(file);
        XNamespace android = "http://schemas.android.com/apk/res/android";
        XNamespace tools = "http://schemas.android.com/tools";
        var root = document.Root ?? throw new InvalidDataException("launcher 清单缺少根节点.");
        var application = root.Element("application") ?? throw new InvalidDataException("launcher 清单缺少应用节点.");
        foreach (var permission in new[] { "android.permission.INTERNET", "com.google.android.gms.permission.AD_ID" })
        {
            root.Add(new XElement("uses-permission", new XAttribute(android + "name", permission),
                new XAttribute(tools + "node", "remove")));
        }

        // 阻止第三方平台在 Unity 加载之前通过 ContentProvider 自动初始化.
        foreach (var name in new[]
        {
            "com.google.firebase.provider.FirebaseInitProvider",
            "com.facebook.internal.FacebookInitProvider",
            "com.facebook.FacebookContentProvider",
            "com.google.android.gms.ads.MobileAdsInitProvider",
            "com.applovin.sdk.AppLovinInitProvider"
        })
        {
            application.Add(new XElement("provider", new XAttribute(android + "name", name),
                new XAttribute(tools + "node", "remove")));
        }

        // 在运行时本地适配器之外再显式关闭原生自动采集.
        foreach (var name in new[]
        {
            "firebase_analytics_collection_deactivated", "firebase_crashlytics_collection_enabled",
            "firebase_data_collection_default_enabled", "com.facebook.sdk.AutoInitEnabled",
            "com.facebook.sdk.AutoLogAppEventsEnabled", "com.facebook.sdk.AdvertiserIDCollectionEnabled"
        })
        {
            var value = name.EndsWith("_deactivated", System.StringComparison.Ordinal) ? "true" : "false";
            var item = new XElement("meta-data", new XAttribute(android + "name", name),
                new XAttribute(android + "value", value));
            // 只替换游戏清单中已声明的两项, 其他开关由本次隔离包首次声明.
            if (name == "com.facebook.sdk.AutoLogAppEventsEnabled" ||
                name == "com.facebook.sdk.AdvertiserIDCollectionEnabled")
                item.Add(new XAttribute(tools + "node", "replace"));
            application.Add(item);
        }
        document.Save(file);
    }
}
#endif
