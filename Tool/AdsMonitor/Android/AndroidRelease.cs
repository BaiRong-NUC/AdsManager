using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace AdsMonitor.Editor
{
    /// <summary>只在独立构建工程的 Editor 目录中编译, 按宿主的场景和正式签名生成 AAB.</summary>
    public static class AndroidRelease
    {
        /// <summary>读取打包脚本指定的参数, 保持密钥口令只在正式签名配置和构建进程内使用.</summary>
        /// <param name="name">需要读取的 Unity 命令行参数名.</param>
        /// <returns>参数后面的非空值, 缺失时终止本次构建.</returns>
        private static string Argument(string name)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(arguments, name);
            if (index < 0 || index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index + 1]))
                throw new ArgumentException($"缺少构建参数 {name}.", nameof(name));
            return arguments[index + 1];
        }

        /// <summary>Unity BatchMode 调用入口. 构建失败时抛出异常, 让调用方取得非零退出码.</summary>
        public static void Build()
        {
            // 临时工程独占 Editor 设置. 缺少 Android 模块或场景时中止, 避免产出空包.
            if (!Application.isBatchMode || EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android ||
                !BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Android, BuildTarget.Android))
                throw new InvalidOperationException("本入口需要 Android Build Support 和 Android 批处理模式.");

            string[] scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray();
            if (scenes.Length == 0 || scenes.Any(path => !File.Exists(path)))
                throw new InvalidOperationException("请检查工程 Build Settings 中启用的场景及其文件.");

            // 每次从构建脚本指定的位置读取签名配置. 只传递文件路径, 配置文件不复制到游戏资源中.
            var signing = JsonUtility.FromJson<Signing>(File.ReadAllText(Argument("-adsSigningConfig")));
            if (signing == null || string.IsNullOrEmpty(signing.keystorePassword) ||
                string.IsNullOrEmpty(signing.keyAliasPassword))
                throw new InvalidOperationException("Android 签名配置不完整.");

            string output = Argument("-adsBundleOutput");
            EditorUserBuildSettings.buildAppBundle = true;
            EditorUserBuildSettings.exportAsGoogleAndroidProject = false;
            EditorUserBuildSettings.development = false;
            EditorUserBuildSettings.allowDebugging = false;
            EditorUserBuildSettings.connectProfiler = false;
            PlayerSettings.Android.useCustomKeystore = true;
            PlayerSettings.Android.keystoreName = Argument("-adsKeystore");
            PlayerSettings.Android.keyaliasName = Argument("-adsKeyAlias");
            try
            {
                // 使用正式构建选项和原工程的构建回调. 文件写入成功后由脚本二次核对包名、版本及证书.
                PlayerSettings.Android.keystorePass = signing.keystorePassword;
                PlayerSettings.Android.keyaliasPass = bool.Parse(Argument("-adsUseStorePassword"))
                    ? signing.keystorePassword
                    : signing.keyAliasPassword;
                // 局部编译符号只作用于本次 Player 构建. 普通 Release 和宿主工程的宏定义互相独立.
                bool localFiles = Environment.GetCommandLineArgs().Contains("-adsLocalFiles");
                BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = output,
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    extraScriptingDefines = localFiles ? new[] { "ADS_MANAGER_LOCAL_FILES" } : Array.Empty<string>(),
                    options = BuildOptions.None
                });
                if (report.summary.result != BuildResult.Succeeded || !File.Exists(output))
                    throw new InvalidOperationException($"AAB 构建失败, 结果 {report.summary.result}, 错误数 {report.summary.totalErrors}.");

                Debug.Log($"[AdsMonitor] AAB OK, scenes={scenes.Length}, localFiles={localFiles}, time={report.summary.totalTime}.");
            }
            finally
            {
                // 即使 Gradle 构建失败也清除编辑器本轮使用的两个临时口令.
                PlayerSettings.Android.keystorePass = string.Empty;
                PlayerSettings.Android.keyaliasPass = string.Empty;
            }
        }

        /// <summary>字段名与宿主 AndroidSigning.json 对齐, 由 Unity 序列化器直接赋值.</summary>
        [Serializable]
        private sealed class Signing
        {
            public string keystorePassword = string.Empty; // 密钥库的解锁口令.
            public string keyAliasPassword = string.Empty; // 指定别名的签名口令.
        }
    }
}
