#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

/// <summary>只在 Ant 的独立验证副本中运行, 使用 Unity 的真实包解析与 Android 依赖生成器.</summary>
public static class AntAdsImportCheck
{
    /// <summary>验证插件、全平台宏、项目资源和适配器, 不创建广告实例或运行场景.</summary>
    public static void Execute()
    {
        // 只调用副本中编译的真实宿主与记录后端, 在启动平台前检查业务配置.
        AntHostCheck.Execute();
        ValidateDependencies();
        ValidateUiScripts();

        // 同步后读取实际脚本宏, 并保留所有无关的自定义符号.
        AntGame.Editor.SdkPresenceDefines.SyncDefinesMenu();
        var expected = new[] { "ADJUST_SDK", "APPLOVIN_MAX", "FIREBASE_ANALYTICS", "FIREBASE_CRASHLYTICS", "FIREBASE_REMOTE_CONFIG" };
        foreach (var target in new[] { NamedBuildTarget.Android, NamedBuildTarget.iOS, NamedBuildTarget.Standalone })
        {
            PlayerSettings.GetScriptingDefineSymbols(target, out var symbols);
            if (expected.Except(symbols).Any())
                throw new InvalidOperationException("SDK 宏不完整 " + target.TargetName);
        }
        Debug.Log("QA139 defines PASS");

        // 检查模型能从 Unity Resources 读取, 配置取原工程已填写资源, 只验证存在性.
        var sdk = typeof(LSFramework.Ads.AdsManager).Assembly;
        var asset = sdk.GetType("LSFramework.Ads.Decision.Model.EcpmModelAsset", true);
        var read = asset.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(asset.FullName, "Read");
        var bytes = (byte[])read.Invoke(null, null);
        var model = AssetDatabase.LoadAssetAtPath<TextAsset>(
            "Packages/com.lsframework.ads/Runtime/Decision/Model/Resources/AdsManager/model.bytes");
        if (model == null || bytes == null || bytes.Length == 0 || !model.bytes.SequenceEqual(bytes))
            throw new InvalidOperationException("从 SDK 实际入口读取的模型与包内模型不一致.");
        var settings = AppLovinSettings.Instance;
        if (string.IsNullOrWhiteSpace(settings.SdkKey) || settings.AdMobAndroidAppId?.StartsWith("ca-app-pub-", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("MAX 项目配置缺失.");
        Debug.Log("QA139 SDK " + sdk.GetName().Name + " model=" + bytes.Length + " Android settings PASS");

        // iOS 工程可先校验插件与代码. 单独输出签名前需要的三项状态, 只报告布尔值.
        var bundle = PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.iOS);
        var bundleConfigured = !string.IsNullOrWhiteSpace(bundle) && !bundle.Contains("com.unity.template");
        var hasPlist = Directory.EnumerateFiles("Assets", "GoogleService-Info.plist", SearchOption.AllDirectories).Any();
        var hasAppId = settings.AdMobIosAppId?.StartsWith("ca-app-pub-", StringComparison.Ordinal) == true;
        Debug.Log($"QA139 iOS bundleConfigured={bundleConfigured} firebasePlist={hasPlist} adMobAppId={hasAppId}");

        // 与 AppLovin 的打包预处理采用相同的查询逻辑, 排除目录看似齐全而插件未识别的情况.
        var manager = typeof(AppLovinMax.Scripts.IntegrationManager.Editor.AppLovinPackageManager);
        var check = manager.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "IsAdapterInstalled" && method.GetParameters().Length == 3);
        var networks = Directory.GetDirectories("Assets/MaxSdk/Mediation");
        if (networks.Length != 18)
            throw new InvalidOperationException("MAX 聚合网络数量不匹配.");
        foreach (var path in networks)
        {
            var name = Path.GetFileName(path);
            if (!(bool)check.Invoke(null, new object[] { name, null, null }))
                throw new InvalidOperationException("MAX 无法识别适配器 " + name);
        }
        Debug.Log("QA139 MAX 18 adapters PASS");

#if UNITY_ANDROID
        // 仅触发 EDM4U 根据声明更新 Gradle 模板, 与游戏运行及平台网络请求隔离.
        var resolver = Type.GetType("GooglePlayServices.PlayServicesResolver, Google.JarResolver", true);
        var resolve = resolver.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(method => method.Name == "ResolveSync");
        var arguments = resolve.GetParameters().Select(p => p.ParameterType == typeof(bool) ? true : p.DefaultValue).ToArray();
        var result = resolve.Invoke(null, arguments);
        Debug.Log("QA139 EDM4U " + result);
        if (!(result is true))
            throw new InvalidOperationException("EDM4U 解析失败.");
#endif
        AssetDatabase.SaveAssets();
        Debug.Log("QA139 " + EditorUserBuildSettings.activeBuildTarget + " import PASS");
    }

    /// <summary>核对 Ant 界面预制体上的脚本绑定, 捕获重建脚本 GUID 后只有打包时才报告的丢失引用.</summary>
    private static void ValidateUiScripts()
    {
        // 由 Unity 解析预制体和嵌套组件, 包含当前关卡未打开的页面及暂时隐藏的子节点.
        const string directory = "Assets/AntGame/Resources/UI";
        var files = AssetDatabase.FindAssets("t:Prefab", new[] { directory });
        if (files.Length == 0)
            throw new DirectoryNotFoundException("找不到 Ant 界面预制体 " + directory);

        // 旧地图当前处于隐藏状态, 单独核对关卡节点根脚本. 仅检查悬空组件无法发现组件被整个移除的情况.
        var nodePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(directory + "/LevelNode.prefab");
        if (nodePrefab == null || !nodePrefab.TryGetComponent<AntGame.UI.HomeLevelNode>(out _))
            throw new InvalidDataException("LevelNode 缺少 HomeLevelNode 脚本.");

        foreach (var guid in files)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (root == null)
                throw new InvalidDataException("无法读取界面预制体 " + path);
            foreach (var node in root.GetComponentsInChildren<Transform>(true))
            {
                if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(node.gameObject) > 0)
                    throw new InvalidDataException($"界面节点缺少脚本, path={path}, node={node.name}.");
            }
        }
        Debug.Log($"QA139 Ant UI scripts PASS prefabs={files.Length}");
    }

    /// <summary>使用 Unity 实际注册的包与编译结果核对版本和来源, 防止旧程序集掩盖缺失的依赖.</summary>
    private static void ValidateDependencies()
    {
        // 根包必须来自当前联合验证的本地 SDK. 只接受七个精确版本的官方包.
        var packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
        var sdk = packages.Single(item => item.name == "com.lsframework.ads");
        if (sdk.source != UnityEditor.PackageManager.PackageSource.Local || sdk.dependencies.Length != 7)
            throw new InvalidDataException("SDK 来源或依赖数量不符.");
        foreach (var dependency in sdk.dependencies)
        {
            var package = packages.Single(item => item.name == dependency.name);
            if (package.version != dependency.version)
                throw new InvalidDataException("实际加载的包版本不符 " + dependency.name);
        }

        // EDM4U 在编辑器解析原生库. 其他六个插件必须真实出现在 SDK 程序集的引用表中.
        var expected = new[]
        {
            "MaxSdk.Scripts", "AdjustSdk.Scripts", "Firebase.App", "Firebase.Analytics",
            "Firebase.RemoteConfig", "Firebase.Crashlytics"
        };
        var references = typeof(LSFramework.Ads.AdsManager).Assembly.GetReferencedAssemblies();
        var missing = expected.Except(references.Select(item => item.Name)).ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException("SDK 程序集缺少依赖 " + string.Join(", ", missing));
        Debug.Log("QA139 UPM and SDK references PASS");
    }
}
#endif
