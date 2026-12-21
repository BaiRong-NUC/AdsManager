#requires -Version 7.4
<#
.SYNOPSIS
在全新 Unity 工程验证指定 Git 地址和依赖来源, 只读取插件与模型.
.PARAMETER Label
独立验证工程的目录名.
.PARAMETER Url
Unity Package Manager 接收的完整 Git 包地址.
.PARAMETER Revision
锁文件预期的完整 Git 提交编号.
.PARAMETER UnityEditor
待验证版本的 Unity.exe, 默认使用 Ant 当前的 6000.3.30f1.
.PARAMETER ArchiveCache
七个官方归档的目录. 每次安装前复核摘要, 缺少时才下载.
.OUTPUTS
Unity 进程状态、Git 锁定结果、SDK 和模型的导入结果.
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^[a-zA-Z0-9]+$')] [string]$Label,
    [Parameter(Mandatory)] [string]$Url,
    [Parameter(Mandatory)] [string]$Revision,
    [string]$UnityEditor = 'D:/Unity/UnityEditor/6000.3.30f1/Editor/Unity.exe',
    [string]$ArchiveCache = "$PSScriptRoot/../../TMP/AdsSdk/DownloadTest"
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$project = Join-Path $repo "TMP/AdsGitChecks/$Label"
$editorPath = (Resolve-Path -LiteralPath $UnityEditor).Path
if (Test-Path -LiteralPath $project) { throw "工程目录已存在 $project." }
foreach ($directory in 'Assets/Editor','ProjectSettings','Packages') {
    [void][System.IO.Directory]::CreateDirectory("$project/$directory")
}

# 空白工程只带引擎内置模块. 安装依赖后再用 Package Manager 添加真实的 Git URL.
$manifest = @{ dependencies = @{ 'com.unity.ugui' = '2.0.0' } }
foreach ($module in 'androidjni','animation','audio','imageconversion','jsonserialize','physics','physics2d','ui','unitywebrequest','unitywebrequesttexture') {
    $manifest.dependencies["com.unity.modules.$module"] = '1.0.0'
}

# 空白工程由当前编辑器导入, 七个归档由统一下载脚本验证摘要.
$archives = & "$PSScriptRoot/Get-AdsDependencies.ps1" -Destination $ArchiveCache
foreach ($archive in $archives) {
    $name = (Split-Path $archive -Leaf) -replace '-\d+\.\d+\.\d+\.tgz$', ''
    $manifest.dependencies[$name] = 'file:' + $archive.Replace('\','/')
}
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$project/Packages/manifest.json" -Encoding utf8NoBOM
[System.IO.File]::WriteAllText("$project/InstallUrl.txt", $Url)

# 用实际 Client.Add 接口安装. 域重载之后继续检查 Unity 资源和程序集.
@'
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

/// <summary>验证独立工程的安装与域重载结果.</summary>
[InitializeOnLoad]
public static class AdsGitInstall
{
    private const string Started = "AdsGitInstall.Started"; // 域重载时恢复检查.
    private static AddRequest _request; // Package Manager 本次安装请求.

    /// <summary>导入引起重编译后继续核对程序集, 避免重复安装.</summary>
    static AdsGitInstall()
    {
        if (SessionState.GetBool(Started, false))
            EditorApplication.update += Check;
    }

    /// <summary>只添加指定 URL 的 SDK 包.</summary>
    public static void Run()
    {
        SessionState.SetBool(Started, true);
        SessionState.SetFloat("AdsGitInstall.Time", (float)EditorApplication.timeSinceStartup);
        _request = Client.Add(File.ReadAllText("InstallUrl.txt"));
        EditorApplication.update += Check;
    }

    /// <summary>核对 Git 包来源、插件、正式入口、模型和版本, 每次独立运行只检查一次.</summary>
    private static void Check()
    {
        try
        {
            // 等待 UPM 完成. 安装或编译失败时输出可定位的具体错误.
            if (EditorApplication.timeSinceStartup - SessionState.GetFloat("AdsGitInstall.Time", 0) > 160)
                throw new TimeoutException("等待安装或编译超时.");
            if (_request != null && !_request.IsCompleted)
                return;
            if (_request?.Status == StatusCode.Failure)
                throw new InvalidOperationException(_request.Error.message);
            if (EditorUtility.scriptCompilationFailed)
                throw new InvalidOperationException("脚本编译失败.");
            if (EditorApplication.isUpdating || EditorApplication.isCompiling)
                return;

            // 检查域重载后实际加载的 SDK 和全部标准依赖类型, 确认程序集都能访问.
            var package = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().SingleOrDefault(item => item.name == "com.lsframework.ads");
            if (package == null || package.source != PackageSource.Git)
                return;
            var manager = Type.GetType("LSFramework.Ads.AdsManager, AdsManager");
            var max = Type.GetType("MaxSdk, MaxSdk.Scripts");
            var app = Type.GetType("Firebase.FirebaseApp, Firebase.App");
            var analytics = Type.GetType("Firebase.Analytics.FirebaseAnalytics, Firebase.Analytics");
            var remote = Type.GetType("Firebase.RemoteConfig.FirebaseRemoteConfig, Firebase.RemoteConfig");
            var crashlytics = Type.GetType("Firebase.Crashlytics.Crashlytics, Firebase.Crashlytics");
            var adjust = Type.GetType("AdjustSdk.Adjust, AdjustSdk.Scripts");
            if (manager == null || max == null || app == null || analytics == null || remote == null || crashlytics == null || adjust == null)
                return;
            var maxVersion = (string)max.GetProperty("Version").GetValue(null);
            if (maxVersion != "9.7.1" || package.version != "1.0.0" || manager.GetMethod("IsInterstitialReady") == null)
                throw new InvalidDataException("入口或版本不符.");

            // 不触发广告或分析初始化, 只从生产 Resources 路径核对模型内容.
            var model = Resources.Load<TextAsset>("AdsManager/model");
            if (model == null)
                throw new InvalidDataException("未加载到内置模型.");
            using var sha = SHA256.Create();
            var hash = BitConverter.ToString(sha.ComputeHash(model.bytes)).Replace("-", "");
            if (hash != "287ABAE8A28854598B857B39BA354458DB6DE998655A0880F0F2A6AE5F19C421")
                throw new InvalidDataException("模型校验失败.");
            Debug.Log("GitInstall PASS " + package.packageId + " MAX=" + maxVersion + " analytics=" + analytics.Assembly.GetName().Name
                + " remote=" + remote.Assembly.GetName().Name + " crashlytics=" + crashlytics.Assembly.GetName().Name
                + " adjust=" + adjust.Assembly.GetName().Name + " model=" + model.bytes.Length);
            SessionState.SetBool(Started, false);
            EditorApplication.Exit(0);
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            SessionState.SetBool(Started, false);
            EditorApplication.Exit(1);
        }
    }
}
'@ | Set-Content -LiteralPath "$project/Assets/Editor/AdsGitInstall.cs" -Encoding utf8NoBOM

# 使用无交互环境模拟用户已有的 Git 访问权限, 只在专用工程里运行编辑器.
$arguments = @('-batchmode', '-nographics', '-silent-crashes', '-disable-analytics', '-noAudio',
    '-projectPath', ('"' + $project + '"'), '-executeMethod', 'AdsGitInstall.Run',
    '-logFile', ('"' + "$project/Import.log" + '"'))
$environment = @{
    GIT_TERMINAL_PROMPT = '0'
    GCM_INTERACTIVE = 'Never'
    GIT_SSH_COMMAND = 'ssh -o BatchMode=yes -o ConnectTimeout=15 -o StrictHostKeyChecking=yes'
}
$editor = Start-Process -FilePath $editorPath -WindowStyle Hidden -ArgumentList $arguments -Environment $environment -Wait -PassThru
Select-String -LiteralPath "$project/Import.log" -Pattern 'GitInstall PASS|error CS|warning CS' | Select-Object -First 14
if ($editor.ExitCode -ne 0 -or !(Select-String -LiteralPath "$project/Import.log" -Pattern 'GitInstall PASS' -Quiet)) { throw "安装检查失败 $Label." }

# 对照锁文件中的来源和提交, 确认未从其他位置重复解析依赖.
$lock = (Get-Content -LiteralPath "$project/Packages/packages-lock.json" -Raw | ConvertFrom-Json -AsHashtable).dependencies
$sdk = $lock['com.lsframework.ads']
$tarballs = @($lock.Values | Where-Object { $_.source -eq 'local-tarball' })
if ($sdk.hash -ne $Revision -or $sdk.source -ne 'git' -or $sdk.version -ne $Url) { throw 'Git 锁文件不符.' }
if ($tarballs.Count -ne 7 -or $sdk.dependencies.Count -ne 7) { throw 'UPM 依赖数量不符.' }
Write-Output "$Label 已锁定 $Revision, 独立 tarball 数量 $($tarballs.Count)."
