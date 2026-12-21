<#
.SYNOPSIS
仅用本机 Unity 编译器校验宿主插件, 不启动游戏和平台.
.PARAMETER UnityData
所用 Unity 版本的 Editor/Data 绝对路径.
.PARAMETER MaxScripts
游戏或 UPM 包内的 MAX Scripts 目录.
.PARAMETER MaxEditorAssembly
游戏已经编译的编辑器 MAX 程序集.
.PARAMETER FirebasePlugins
Firebase 四件套的 Plugins 目录.
.PARAMETER FirebaseIosPlugins
Firebase iOS 预编译 DLL 目录. 默认使用 FirebasePlugins/iOS.
.PARAMETER AdjustScripts
Adjust 5.6.0 的 Scripts 源码目录.
.PARAMETER Runtime
本次待校验的 SDK 运行时目录.
.OUTPUTS
各平台的编译结果, 任何引用缺失或编译问题都中断本次校验.
#>
param(
    [Parameter(Mandatory)] [string]$UnityData,
    [Parameter(Mandatory)] [string]$MaxScripts,
    [Parameter(Mandatory)] [string]$MaxEditorAssembly,
    [Parameter(Mandatory)] [string]$FirebasePlugins,
    [string]$FirebaseIosPlugins = '',
    [Parameter(Mandatory)] [string]$AdjustScripts,
    [string]$Runtime = 'SDK/Runtime'
)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($FirebaseIosPlugins)) {
    $FirebaseIosPlugins = Join-Path $FirebasePlugins 'iOS'
}

# 使用目标版本自带的编译器与标准库, 两个 Unity 版本的目录布局不同.
$compiler = Join-Path $UnityData 'DotNetSdkRoslyn/csc.dll'
$runner = Join-Path $UnityData 'NetCoreRuntime/dotnet.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    $runner = Join-Path $UnityData 'DotNetSdk/dotnet.exe'
    $compiler = Get-ChildItem -Path "$UnityData/DotNetSdk/sdk/*/Roslyn/bincore/csc.dll" | Select-Object -First 1 -ExpandProperty FullName
}
$standard = @(
    "-r:$UnityData/NetStandard/ref/2.1.0/netstandard.dll"
    "-r:$UnityData/NetStandard/compat/2.1.0/shims/netfx/mscorlib.dll"
)
$engine = Get-ChildItem -LiteralPath "$UnityData/Managed/UnityEngine" -File -Filter 'UnityEngine*.dll' | ForEach-Object { "-r:$($_.FullName)" }
$options = @('-noconfig', '-nostdlib', '-nologo', '-langversion:9.0', '-target:library', '-warnaserror+')
$sources = Get-ChildItem -LiteralPath $Runtime -Recurse -File -Filter '*.cs' | Select-Object -ExpandProperty FullName
$pluginSources = Get-ChildItem -LiteralPath $MaxScripts -Recurse -File -Filter '*.cs' | Where-Object { $_.FullName -notmatch '[\\/]Editor[\\/]' } | Select-Object -ExpandProperty FullName
$adjustSources = Get-ChildItem -LiteralPath $AdjustScripts -Recurse -File -Filter '*.cs' | Where-Object { $_.FullName -notmatch '[\\/]Editor[\\/]' } | Select-Object -ExpandProperty FullName
$version = Split-Path (Split-Path (Split-Path $UnityData)) -Leaf

<#
.SYNOPSIS
收集 AdsManager 编译所需的 Firebase 预编译程序集引用.
.PARAMETER PlatformFolder
当前目标平台实际导入的 Firebase DLL 目录.
.OUTPUTS
返回传给 csc 的 -r 参数列表.
#>
function Get-FirebaseReferences([string]$PlatformFolder) {
    $references = @()
    foreach ($name in 'Firebase.App.dll','Firebase.Analytics.dll','Firebase.RemoteConfig.dll','Firebase.Crashlytics.dll') {
        $path = Join-Path $PlatformFolder $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "缺少 Firebase 程序集 $path." }
        $references += "-r:$path"
    }
    foreach ($name in 'Firebase.Platform.dll','Firebase.TaskExtension.dll','Google.MiniJson.dll') {
        $path = Join-Path $FirebasePlugins $name
        if (Test-Path -LiteralPath $path -PathType Leaf) { $references += "-r:$path" }
    }
    return $references
}

# 分平台编译 MAX 真实源码. 编辑器直接引用宿主当前已生成的 DLL, 只在本仓库落盘.
foreach ($target in 'UNITY_ANDROID', 'UNITY_IOS', 'UNITY_ANDROID,UNITY_EDITOR') {
    # 目录名不保留平台定义中的逗号, 避免 Roslyn 将输出路径拆成多个文件参数.
    $safeTarget = $target.Replace(',', '_')
    $output = Join-Path (Get-Location).Path "TMP/Ads139/$version/$safeTarget"
    [void][System.IO.Directory]::CreateDirectory($output)
    $defines = "-define:UNITY_5_3_OR_NEWER,UNITY_2019_4_OR_NEWER,UNITY_2020_1_OR_NEWER,UNITY_2021_1_OR_NEWER,UNITY_2022_1_OR_NEWER,UNITY_6000_0_OR_NEWER,$target"
    $maxAssembly = $MaxEditorAssembly
    if ($target -notmatch 'UNITY_EDITOR') {
        $maxAssembly = "$output/MaxSdk.Scripts.dll"
        & $runner $compiler @options @standard @engine $defines "-out:$maxAssembly" @pluginSources
        if ($LASTEXITCODE) { throw "MAX 编译失败 $version $target." }
    }

    # Adjust 与 MAX 一样按目标平台编译源码, 生成与 UPM 包同名程序集供 SDK 引用.
    $adjustAssembly = "$output/AdjustSdk.Scripts.dll"
    & $runner $compiler @options @standard @engine $defines "-out:$adjustAssembly" @adjustSources
    if ($LASTEXITCODE) { throw "Adjust 编译失败 $version $target." }

    # Firebase 按平台选择实际导入的 DLL, SDK 按 Unity C# 9 及警告即错误执行检查.
    $firebaseFolder = if ($target -eq 'UNITY_IOS') { $FirebaseIosPlugins } else { $FirebasePlugins }
    $firebaseReferences = @(Get-FirebaseReferences $firebaseFolder)
    & $runner $compiler @options @standard @engine $defines "-r:$maxAssembly" "-r:$adjustAssembly" @firebaseReferences "-out:$output/AdsManager.dll" @sources
    if ($LASTEXITCODE) { throw "AdsManager 编译失败 $version $target." }
    Write-Output "$version $target AdsManager 编译通过."
}
