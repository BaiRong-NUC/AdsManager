#Requires -Version 5.1
<#
.SYNOPSIS
校验 Unity Release AAB, 用工程的正式签名生成适配手机的拆分 APK 并执行覆盖安装.
.PARAMETER ProjectPath
Unity 游戏工程. 与 build-release.ps1 使用相同的默认工程和 ADS_MONITOR_PROJECT 设置.
.PARAMETER Aab
指定的 AAB 文件. 默认从游戏 Builds/Android 选取本工具为该包生成的最新正式产物.
.PARAMETER Device
在线设备的 ADB 序列号. 单台自动选择, 多台时提示选择.
.PARAMETER UnityEditor
可选的 Unity.exe 路径, 用于定位该版本自带的 JDK 和 bundletool.
.PARAMETER SigningConfig
正式签名配置文件. 默认使用游戏工程的 BuildConfig/AndroidSigning.json.
.PARAMETER NoInstall
仅为已连接的设备生成签名 APK 集合并验证, 不执行安装.
.OUTPUTS
正常安装后返回包名、版本号和设备标识. NoInstall 返回已验证的 .apks 文件位置.
.EXAMPLE
.\install-aab.ps1 -Device emulator-5554
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Low')]
param(
    [string]$ProjectPath,
    [string]$Aab,
    [string]$Device,
    [string]$UnityEditor,
    [string]$SigningConfig,
    [switch]$NoInstall
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Android/Common.ps1"

<#
.SYNOPSIS
查找本机 ADB. 复用观测台已有的配置, 最后尝试 Unity 随附的 Android SDK.
.PARAMETER Player
Unity 的 AndroidPlayer 目录.
.OUTPUTS
可执行 adb.exe 的绝对路径.
#>
function Find-AdsAndroidBridge {
    param([string]$Player)
    $fromPath = Get-Command adb.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $candidates = @($env:ADB_PATH, $fromPath.Source)
    foreach ($sdk in $env:ANDROID_SDK_ROOT, $env:ANDROID_HOME, "$env:LOCALAPPDATA/Android/Sdk", 'D:/Android/Android SDK', "$Player/SDK") {
        if ($sdk) { $candidates += (Join-Path $sdk 'platform-tools/adb.exe') }
    }
    foreach ($path in $candidates) {
        if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) { return Resolve-AdsLocalPath $path }
    }
    throw '找不到 adb.exe, 请设置 ADB_PATH 或 ANDROID_SDK_ROOT.'
}

<#
.SYNOPSIS
只从已授权的在线设备选择目标, 避免多台手机时安装到错误设备.
.PARAMETER Adb
ADB 可执行文件位置.
.PARAMETER Requested
可选的设备序列号.
.OUTPUTS
目标设备序列号.
#>
function Select-AdsInstallDevice {
    param([string]$Adb, [string]$Requested)
    $result = Invoke-AdsAndroidCommand $Adb @('devices','-l') '设备枚举'
    $online = @(foreach ($line in ($result -split '\r?\n')) {
        if ($line -match '^([A-Za-z0-9_:.\[\]-]+)\s+device(?:\s|$)') { $Matches[1] }
    })
    if (!$online.Count) { throw '请连接手机并在设备上允许 USB 调试, 然后重新运行.' }
    if ($Requested) {
        if ($online -cnotcontains $Requested) { throw "指定的设备 $Requested 未连接或未授权." }
        return $Requested
    }
    if ($online.Count -eq 1) { return $online[0] }

    # 交互模式显示序列号供用户选择. 自动化调用可通过 -Device 跳过询问.
    for ($index = 0; $index -lt $online.Count; $index++) {
        Write-Information "[$($index + 1)] $($online[$index])" -InformationAction Continue
    }
    $answer = Read-Host '请选择要安装的设备编号, 也可以通过 -Device 指定'
    if ($answer -notmatch '^[1-9][0-9]{0,3}$' -or [int]$answer -gt $online.Count) { throw '无效的设备编号.' }
    return $online[[int]$answer - 1]
}

<#
.SYNOPSIS
读取设备上与目标包名完全一致的版本号, 排除其他后缀变体和独立的测试包.
.PARAMETER Adb
ADB 可执行文件位置.
.PARAMETER Serial
已选设备序列号.
.PARAMETER Package
AAB 实际 Android 包名.
.OUTPUTS
已安装的版本号或空值.
#>
function Get-AdsInstalledVersion {
    param([string]$Adb, [string]$Serial, [string]$Package)
    $query = @('-s', $Serial, 'shell', 'pm', 'list', 'packages', '--show-versioncode', '--user', 'current', $Package)
    $packages = Invoke-AdsAndroidCommand $Adb $query '查询设备应用版本'
    $pattern = '(?m)^package:' + [regex]::Escape($Package) + '\s+versionCode:(\d+)\s*$'
    if ($packages -match $pattern) { return [long]$Matches[1] }
    return $null
}

<#
.SYNOPSIS
为指定设备生成 APK 集合, 让 bundletool 从短期私有文件读取口令, 命令行只含路径.
.PARAMETER Context
当前 Unity 工程及其正式签名文件位置.
.PARAMETER Arguments
包含目标设备、AAB 和 APK 集合输出位置的 bundletool 参数.
.OUTPUTS
成功时无输出, 出错时在释放临时口令文件后报告工具诊断.
#>
function New-AdsDeviceArchive {
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Low')]
    param($Context, [string[]]$Arguments)
    if (!$PSCmdlet.ShouldProcess($Context.Package, '生成本机签名 APK 集合')) { return }
    $signing = Read-AdsSigningConfig $Context.SigningConfig
    $secrets = Join-Path ([IO.Path]::GetTempPath()) ('AdsMonitorSign-' + [Guid]::NewGuid().ToString('N'))
    $storeSecret = Join-Path $secrets 'store'
    $keySecret = Join-Path $secrets 'key'
    [void][IO.Directory]::CreateDirectory($secrets)
    try {
        # 设置仅当前账户可访问的目录权限后再写入. bundletool 的 file: 方式要求 UTF-8 无 BOM.
        $account = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $permissions = New-Object Security.AccessControl.DirectorySecurity
        $permissions.SetAccessRuleProtection($true, $false)
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($account, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $permissions.SetAccessRule($rule)
        Set-Acl -LiteralPath $secrets -AclObject $permissions
        [IO.File]::WriteAllText($storeSecret, $signing.keystorePassword)
        $keyPassword = if ($Context.UseStorePassword) { $signing.keystorePassword } else { $signing.keyAliasPassword }
        [IO.File]::WriteAllText($keySecret, $keyPassword)
        $flags = @("--ks=$($Context.Keystore)", "--ks-key-alias=$($Context.KeyAlias)",
                   "--ks-pass=file:$storeSecret", "--key-pass=file:$keySecret")
        $null = Invoke-AdsAndroidCommand $Context.Java ($Arguments + $flags) '生成签名 APK 集合'
    } finally {
        # 只删除本轮创建的两个固定文件, 目录中若有其他内容则保留并报告问题.
        [IO.File]::Delete($storeSecret)
        [IO.File]::Delete($keySecret)
        [IO.Directory]::Delete($secrets, $false)
    }
}

# 使用最新的同包正式产物. 用户指定路径时仍校验包名与签名, 明确排除其他游戏和中间产物.
$context = Get-AdsAndroidProject $ProjectPath $UnityEditor $SigningConfig
Test-AdsReleaseSigning $context
if (!$Aab) {
    $buildDirectory = Join-Path $context.Root 'Builds/Android'
    $latest = Get-ChildItem -LiteralPath $buildDirectory -File -Filter "$($context.Package)_Release_*.aab" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$latest) { throw '当前游戏还没有正式 AAB. 请先运行 build-release.ps1, 或使用 -Aab 指定文件.' }
    $Aab = $latest.FullName
}
$Aab = Resolve-AdsLocalPath $Aab
if ([IO.Path]::GetExtension($Aab) -ne '.aab') { throw '请选择 Android App Bundle (.aab).' }
$adb = Find-AdsAndroidBridge $context.Player
$serial = Select-AdsInstallDevice $adb $Device
Write-Information "[1/3] $serial  $Aab" -InformationAction Continue
$bundle = Get-AdsReleaseBundle $context $Aab
$installed = Get-AdsInstalledVersion $adb $serial $bundle.Package
if (!$NoInstall -and $null -ne $installed -and $installed -gt $bundle.Code) {
    throw "手机上已有更高版本 $installed, 当前 AAB 为 $($bundle.Code). 请构建较新的版本."
}
$operation = if ($NoInstall) { '生成并校验拆分 APK 集合' } else { '生成拆分 APK 并安装' }
if (!$PSCmdlet.ShouldProcess("$serial $($bundle.Package) $($bundle.Code)", $operation)) { return }

# 每轮产生独立的 APKS, 只将本轮设备和签名对应的文件传给安装命令.
$cache = Join-Path $context.Root 'Build/AdsMonitorApks'
[void][IO.Directory]::CreateDirectory($cache)
$archive = Join-Path $cache ("$($bundle.Package)-$($bundle.Code)-" + [guid]::NewGuid().ToString('N') + '.apks')
# bundletool 与 ADB 通信会打开 JDK 本地域套接字, 选择实际目录而非 Windows 短路径.
$tool = @("-Djdk.net.unixdomain.tmpdir=$cache", '-jar', $context.Bundletool)
$destination = @("--adb=$adb", "--device-id=$serial")
$retain = $false
try {
    Write-Information "[2/3] 为 $serial 生成 $($bundle.Package) $($bundle.Version) ($($bundle.Code)) 的拆分 APK." -InformationAction Continue
    $build = $tool + @('build-apks', "--bundle=$Aab", "--output=$archive", '--connected-device') + $destination
    New-AdsDeviceArchive $context $build -Confirm:$false
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $apks = @($zip.Entries | Where-Object { $_.FullName -like '*.apk' -and $_.Length -gt 0 })
        if (!$zip.GetEntry('toc.pb') -or !$apks.Count) { throw '生成的 APKS 缺少目录或安装文件.' }
    } finally {
        $zip.Dispose()
    }
    if ($NoInstall) {
        $retain = $true
        Write-Information "[3/3] 已生成 $($apks.Count) 个 APK, 保留设备安装集合." -InformationAction Continue
        Write-Output $archive
        return
    }

    # 使用标准升级安装, 由 Android 核对原签名. 仅在包名和版本号都能从设备反查时报告成功.
    Write-Information "[3/3] 正在安装 $($apks.Count) 个 APK 并核实设备版本…" -InformationAction Continue
    $install = $tool + @('install-apks', "--apks=$archive", '--timeout-millis=180000') + $destination
    $null = Invoke-AdsAndroidCommand $context.Java $install 'Android 安装'
    $actual = Get-AdsInstalledVersion $adb $serial $bundle.Package
    if ($actual -ne $bundle.Code) { throw "安装后包名或版本号核对失败, 预期 $($bundle.Package) $($bundle.Code)." }
    Write-Information "安装成功 $($bundle.Package) $($bundle.Version) ($actual) → $serial" -InformationAction Continue
    [pscustomobject]@{ Package = $bundle.Package; Version = $bundle.Version; VersionCode = $actual; Device = $serial }
} finally {
    if (!$retain -and (Test-Path -LiteralPath $archive -PathType Leaf)) { Remove-Item -LiteralPath $archive -Force }
}
