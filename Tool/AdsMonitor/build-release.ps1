#Requires -Version 5.1
<#
.SYNOPSIS
一键调用 Unity 构建正式签名的 Android Release AAB, 可选构建完成后安装到手机.
.PARAMETER ProjectPath
Unity 游戏工程根目录. 未指定时使用 ADS_MONITOR_PROJECT 或本机 Ant 工程.
.PARAMETER UnityEditor
可选的 Unity.exe 路径. 默认依据 ProjectVersion.txt 查找已安装的对应版本.
.PARAMETER SigningConfig
正式签名配置路径, 默认使用工程的 BuildConfig/AndroidSigning.json.
.PARAMETER OutputDir
AAB 输出目录, 默认使用游戏的 Builds/Android.
.PARAMETER GradleHome
本次 Unity 使用的 Gradle 用户目录, 默认使用游戏 Build/AdsMonitorGradle 下的独立缓存.
.PARAMETER LocalFiles
为本次观测包默认开启 AdsTracking 分卷与广告点位调用日志, 使用独立文件名前缀.
.PARAMETER Install
构建完成并校验通过后, 直接安装本轮生成的 AAB.
.PARAMETER ClearData
与 Install 一起使用. 安装和校验成功后清除当前 Android 用户的目标应用数据, 包括进度、设置和本地广告记录.
.PARAMETER Device
与 Install 配合使用的 ADB 设备序列号, 一台已授权设备时会自动选择.
.OUTPUTS
校验通过的 AAB 文件路径. Unity 日志保存在工程的 Builds/Logs.
.EXAMPLE
.\build-release.ps1 -Install
.EXAMPLE
.\build-release.ps1 -LocalFiles -Install -ClearData
#>
[CmdletBinding()]
param(
    [string]$ProjectPath,
    [string]$UnityEditor,
    [string]$SigningConfig,
    [string]$OutputDir,
    [string]$GradleHome,
    [switch]$Install,
    [string]$Device,
    [switch]$LocalFiles,
    [Alias('CleanInstall')] [switch]$ClearData
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Android/Common.ps1"

<#
.SYNOPSIS
向本工具独占的构建副本同步一个目录. 清除副本中的过期源文件, 保留独立的 Unity Library 缓存.
.PARAMETER Source
只读的游戏源目录或已解析的 UPM 包目录.
.PARAMETER Destination
构建副本中仅用于镜像源文件的子目录.
.PARAMETER Workspace
本次构建已验证归属的缓存目录, 用于约束同步范围.
.OUTPUTS
成功时无输出, 同步失败时终止构建.
#>
function Copy-AdsBuildFolder {
    param([string]$Source, [string]$Destination, [string]$Workspace)
    $origin = Resolve-AdsLocalPath $Source
    $target = [IO.Path]::GetFullPath($Destination)
    $prefix = $Workspace + '\'
    if (!$target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        $target.Substring($prefix.Length) -notmatch '^(Assets|Packages|ProjectSettings|LocalPackages\\[a-z0-9._-]+)$' -or
        $origin.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        $target.StartsWith($origin + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "构建副本与源目录存在路径冲突. $target"
    }
    # 已有的副本目录若被改成链接, 不允许镜像操作越过工作区边界.
    foreach ($path in $target, (Split-Path -Parent $target)) {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "副本路径包含重定向目录, 无法同步. $path"
        }
    }
    $PSNativeCommandUseErrorActionPreference = $false
    $copyLog = & robocopy.exe $origin $target /MIR /XJ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "Unity 副本同步失败. $origin $copyLog" }
}

<#
.SYNOPSIS
在独立工程中还原本地 UPM 依赖, 兼容外部 SDK 目录和随游戏保存的 tgz 文件.
.PARAMETER Source
Unity 源工程的绝对路径.
.PARAMETER Workspace
独立 Unity 构建目录.
.OUTPUTS
成功时无输出. 清单与锁文件的重定位只写入副本.
#>
function Copy-AdsUnityDependencySet {
    param([string]$Source, [string]$Workspace)
    $manifestFile = Join-Path $Workspace 'Packages/manifest.json'
    $lockFile = Join-Path $Workspace 'Packages/packages-lock.json'
    $manifest = [IO.File]::ReadAllText($manifestFile)
    $packages = ($manifest | ConvertFrom-Json).dependencies.PSObject.Properties
    $locked = if (Test-Path -LiteralPath $lockFile) { [IO.File]::ReadAllText($lockFile) } else { '' }
    foreach ($entry in $packages) {
        $original = [string]$entry.Value
        if (!$original.StartsWith('file:')) { continue }
        if ($entry.Name -notmatch '^[a-z0-9][a-z0-9._-]+$') { throw '本地 UPM 包名无效.' }
        $sourcePath = $original.Substring(5)
        if (![IO.Path]::IsPathRooted($sourcePath)) { $sourcePath = Join-Path "$Source/Packages" $sourcePath }
        $sourcePath = Resolve-AdsLocalPath $sourcePath
        $relative = 'LocalPackages/' + $entry.Name
        if (Test-Path -LiteralPath $sourcePath -PathType Container) {
            Copy-AdsBuildFolder $sourcePath (Join-Path $Workspace $relative) $Workspace
        } else {
            # tgz 依赖单独复制, 归档中的包名和版本保持原值.
            $relative += '.tgz'
            Copy-Item -LiteralPath $sourcePath -Destination (Join-Path $Workspace $relative) -Force
        }
        $before = '"' + $original + '"'
        $after = '"file:../' + $relative + '"'
        $manifest = $manifest.Replace($before, $after)
        $locked = $locked.Replace($before, $after)
    }
    [IO.File]::WriteAllText($manifestFile, $manifest)
    if ($locked) { [IO.File]::WriteAllText($lockFile, $locked) }
}

# 正式签名、构建工具或源工程缺失时在同步前终止.
if ($Device -and !$Install) { throw '指定 -Device 时请同时使用 -Install.' }
if ($ClearData -and !$Install) { throw '清除应用数据需要同时指定 -Install -ClearData.' }
$context = Get-AdsAndroidProject $ProjectPath $UnityEditor $SigningConfig
Test-AdsReleaseSigning $context
$source = $context.Root
if (!$OutputDir) { $OutputDir = Join-Path $source 'Builds/Android' }
$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$workspace = [IO.Path]::GetFullPath((Join-Path $source 'Build/AdsMonitorRelease'))
$javaTemp = Join-Path $workspace 'JavaTemp'
if (!$GradleHome) { $GradleHome = Join-Path $source 'Build/AdsMonitorGradle' }
$GradleHome = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($GradleHome)
$logDirectory = Join-Path $source 'Builds/Logs'
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss_fff'
$log = Join-Path $logDirectory "AdsMonitor-Release-$stamp.log"
$versionPart = $context.Version -replace '[^a-zA-Z0-9._-]', '_'
# 观测包单独命名, 日常 install-aab.ps1 自动选择正式包时不会误选带本地日志的构建.
$variant = if ($LocalFiles) { 'Monitor' } else { 'Release' }
$name = "$($context.Package)_${variant}_${versionPart}_$($context.Code)_$stamp.aab"
$pending = Join-Path $workspace "Builds/$name"
$outputFile = Join-Path $OutputDir $name
$marker = Join-Path $workspace '.adsmonitor-project'

# 只复用本工具创建的独立工程. 两次同时启动时, 第二次退出并提示正在构建.
foreach ($path in (Join-Path $source 'Build'), $workspace, (Join-Path $workspace 'LocalPackages')) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "构建目录存在链接, 请核对 $path."
    }
}
if (Test-Path -LiteralPath $workspace) {
    if (!(Test-Path -LiteralPath $marker -PathType Leaf)) {
        throw "已有同名目录, 无法确认属于观测台. $workspace"
    }
} else {
    [void][IO.Directory]::CreateDirectory($workspace)
    [IO.File]::WriteAllText($marker, $source)
}
try {
    $lease = [IO.File]::Open($marker, 'Open', 'Read', 'None')
} catch {
    throw "工程正在构建或副本不可写. $workspace"
}
try {
    # 在独占读取后再确认副本归属. 前次进程意外退出而 Unity 仍运行时, 避免同步其工程资产.
    $reader = [IO.StreamReader]::new($lease, [Text.Encoding]::UTF8, $true, 1024, $true)
    try {
        if ($reader.ReadToEnd() -ne $source) { throw "构建缓存属于其他工程. $workspace" }
    } finally {
        $reader.Dispose()
    }
    $unityLock = Join-Path $workspace 'Temp/UnityLockfile'
    if (Test-Path -LiteralPath $unityLock -PathType Leaf) {
        try {
            [IO.File]::Open($unityLock, 'Open', 'ReadWrite', 'None').Dispose()
        } catch {
            throw "Unity 正在使用构建副本, 请等本轮构建结束. $workspace"
        }
    }
    Write-Information "[1/3] 同步 $($context.Package) $($context.Version) ($($context.Code)) 到独立工程." -InformationAction Continue
    foreach ($folder in $OutputDir, $logDirectory, "$workspace/LocalPackages", "$workspace/Builds", $javaTemp, $GradleHome) {
        [void][IO.Directory]::CreateDirectory($folder)
    }
    foreach ($folder in 'Assets','Packages','ProjectSettings') {
        Copy-AdsBuildFolder (Join-Path $source $folder) (Join-Path $workspace $folder) $workspace
    }
    Copy-AdsUnityDependencySet $source $workspace
    # 编辑器专用入口只放在构建副本中. 正式游戏资产、SDK 与测试替身各自使用原有来源.
    $editorFolder = Join-Path $workspace 'Assets/Editor/AdsMonitorBuild'
    [void][IO.Directory]::CreateDirectory($editorFolder)
    Copy-Item -LiteralPath "$PSScriptRoot/Android/AndroidRelease.cs" -Destination $editorFolder -Force

    # 明确使用 Android 批处理, 只向 Unity 传入配置路径. 本机日志可用于排查依赖下载或编译失败.
    Write-Information "[2/3] Unity $($context.UnityVersion) 正在构建 Release AAB. 日志 $log" -InformationAction Continue
    $unityArgs = @('-batchmode', '-quit', '-silent-crashes', '-disable-analytics', '-noAudio',
        '-projectPath', ('"' + $workspace + '"'), '-buildTarget', 'Android',
        '-executeMethod', 'AdsMonitor.Editor.AndroidRelease.Build',
        '-adsSigningConfig', ('"' + $context.SigningConfig + '"'),
        '-adsKeystore', ('"' + $context.Keystore + '"'),
        '-adsKeyAlias', ('"' + $context.KeyAlias + '"'),
        '-adsUseStorePassword', $context.UseStorePassword.ToString(),
        '-adsBundleOutput', ('"' + $pending + '"'), '-logFile', ('"' + $log + '"'))
    if ($LocalFiles) {
        $unityArgs += '-adsLocalFiles'
    }
    # 只修改 Unity 子进程环境. 部分 Windows 短路径会导致 JDK 本地域套接字连接失败,
    # 独立 Gradle 用户目录也可避免全局镜像脚本移除游戏声明的广告平台仓库.
    $launch = [Diagnostics.ProcessStartInfo]::new()
    $launch.FileName = $context.Editor
    $launch.Arguments = $unityArgs -join ' '
    $launch.WorkingDirectory = $workspace
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $launch.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $launch.EnvironmentVariables['TEMP'] = $javaTemp
    $launch.EnvironmentVariables['TMP'] = $javaTemp
    $launch.EnvironmentVariables['GRADLE_USER_HOME'] = $GradleHome
    $process = [Diagnostics.Process]::Start($launch)
    try {
        $process.WaitForExit()
        $resultCode = $process.ExitCode
    } finally {
        $process.Dispose()
    }
    # 同版本的两种构建使用不同的本地明细默认值, 先核对 Unity 收到的参数再发布对应文件名.
    $buildMarker = '^\[AdsMonitor\] AAB OK, scenes=\d+, localFiles=' + $LocalFiles.IsPresent + ','
    if ($resultCode -ne 0 -or !(Test-Path -LiteralPath $pending -PathType Leaf) -or
        !(Select-String -LiteralPath $log -Pattern $buildMarker -Quiet)) {
        throw "Unity 构建失败, 退出码 $resultCode. 请查看 $log"
    }

    # 避免安装脚本选中构建或复制尚未结束的文件. 完成验证后再发布正式后缀.
    Write-Information '[3/3] 验证本轮正式产物.' -InformationAction Continue
    $bundle = Get-AdsReleaseBundle $context $pending
    if ($bundle.Code -ne $context.Code -or $bundle.Version -cne $context.Version) {
        throw "AAB 版本与源工程不一致, 请检查构建回调. $pending"
    }
    $partial = $outputFile + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    try {
        [IO.File]::Copy($pending, $partial, $false)
        [IO.File]::Move($partial, $outputFile)
    } finally {
        if (Test-Path -LiteralPath $partial -PathType Leaf) { Remove-Item -LiteralPath $partial -Force }
    }
    Remove-Item -LiteralPath $pending -Force
    Write-Information "构建成功 $variant, LocalFiles=$($LocalFiles.IsPresent). $outputFile" -InformationAction Continue
} finally {
    $lease.Dispose()
}

# 合并执行时固定传递本轮刚验证的路径, 不通过目录排序猜测产物.
if ($Install) {
    $installOptions = @{
        ProjectPath = $source
        UnityEditor = $context.Editor
        SigningConfig = $context.SigningConfig
        Aab = $outputFile
        Device = $Device
        ClearData = $ClearData.IsPresent
    }
    & "$PSScriptRoot/install-aab.ps1" @installOptions
} elseif ($LocalFiles) {
    # 分步安装时让用户可以直接复制本轮产物的命令, 兼容自定义输出目录中的空格和单引号.
    $installScript = (Join-Path $PSScriptRoot 'install-aab.ps1').Replace("'", "''")
    $quotedBundle = $outputFile.Replace("'", "''")
    Write-Information "仅完成打包. 安装本次观测包请在 PowerShell 执行 & '$installScript' -Aab '$quotedBundle'" -InformationAction Continue
}
Write-Output $outputFile
