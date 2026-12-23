#Requires -Version 5.1
<#
.SYNOPSIS
用同包名同版本的两个模拟 AAB 检查安装选择、设备回读和清数据时机. 只运行隔离副本, 全部外部命令由本地函数接收.
.OUTPUTS
通过时输出验收结果, 任何误选、误清或漏报都抛出异常.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$folder = Join-Path ([IO.Path]::GetTempPath()) ('AdsInstallTest-' + [guid]::NewGuid().ToString('N'))
$entry = Join-Path $folder 'install-aab.ps1'
$output = Join-Path $folder 'Builds/Android'
$packageName = 'test.ads.install'
$releaseId = 'a' * 32
$monitorId = 'b' * 32
$operations = [Collections.Generic.List[string]]::new()

# 这些替身只为测试提供固定返回值. 安装脚本传入的本机路径和签名参数均不读取.
# 返回虚拟工程、包名和工具位置, 让外部进程调用都落在模拟命令上.
function Get-AdsAndroidProject {
    return [pscustomobject]@{ Root = $folder; Package = $packageName; Player = $folder; Java = 'mock-java' }
}
# 模拟本机签名验证成功, 无返回值.
function Test-AdsReleaseSigning { }
# 提供临时口令占位值, 仅验证模拟打包的参数传递.
function Read-AdsSigningConfig { return @{ keystorePassword = 'mock'; keyAliasPassword = 'mock' } }
# 将模拟工具或产物路径 Path 转换为存在的绝对路径.
function Resolve-AdsLocalPath([string]$Path) { return (Resolve-Path -LiteralPath $Path).Path }
# 返回两种构建共有的包名和版本, 以便发现只核对版本号的回归.
function Get-AdsReleaseBundle {
    return [pscustomobject]@{ Package = $packageName; Version = '1.0'; Code = 7 }
}

<#
.SYNOPSIS
以独立参数校验模拟 ADB 和 bundletool 的目标, 在每个操作实际到达时记录顺序.
.PARAMETER Program
虚拟工具的文件路径.
.PARAMETER Arguments
由安装脚本传入的参数列表.
.PARAMETER Task
未预期命令的诊断名称.
.OUTPUTS
与对应命令一致的模拟文本.
#>
function Invoke-AdsAndroidCommand([string]$Program, [string[]]$Arguments, [string]$Task) {
    if ($Program -eq 'mock-java') {
        if ($Arguments -notcontains '--device-id=qa-1') { throw '打包目标设备错误.' }
        if ($Arguments -contains 'build-apks') {
            # 构建占位文件, 让安装器实际执行 APKS 的结构检查和清理流程.
            $destination = ($Arguments -like '--output=*').Substring(9)
            $archive = [IO.Compression.ZipFile]::Open($destination, 'Create')
            try {
                [void]$archive.CreateEntry('toc.pb')
                $stream = $archive.CreateEntry('base.apk').Open()
                try {
                    $stream.WriteByte(1)
                } finally {
                    $stream.Dispose()
                }
            } finally {
                $archive.Dispose()
            }
            return
        }
        if ($Arguments -contains 'install-apks') {
            $operations.Add('install')
            if ($scenario -eq 'install-failed') { throw '模拟安装失败.' }
            return
        }
    }

    # 只有选中用户、包名、序列号均正确时才接受命令. 其他设备和相似包名不能干扰核对.
    switch ($Arguments -join ' ') {
        'devices -l' { return "qa-1 device model:test" }
        "-s qa-1 shell pm list packages --show-versioncode --user current $packageName" {
            if ($operations.Contains('install')) {
                $operations.Add('version')
                if ($scenario -eq 'wrong-version') { return "package:$packageName versionCode:6" }
            }
            return "package:$packageName versionCode:7"
        }
        "-s qa-1 shell pm path --user current $packageName" { return 'package:/data/app/mock/base.apk' }
        '-s qa-1 shell unzip -p /data/app/mock/base.apk assets/bin/Data/boot.config' {
            $operations.Add('guid')
            if ($scenario -in 'release', 'wrong-build') { return "build-guid=$releaseId" }
            return "build-guid=$monitorId"
        }
        "-s qa-1 shell pm clear --user current $packageName" {
            $operations.Add('clear')
            if ($scenario -eq 'clear-failed') { return 'Failed' }
            return 'Success'
        }
        default { throw "意外的设备操作 $Task." }
    }
}

$previousAdb = $env:ADB_PATH
try {
    # 仅复制待测脚本. 同目录的空 Common.ps1 使上述替身成为唯一的签名与设备入口.
    [void][IO.Directory]::CreateDirectory($output)
    [void][IO.Directory]::CreateDirectory("$folder/Android")
    [IO.File]::WriteAllText("$folder/Android/Common.ps1", '')
    Copy-Item -LiteralPath "$PSScriptRoot/../../../Tool/AdsMonitor/install-aab.ps1" -Destination $entry
    $env:ADB_PATH = "$folder/Android/Common.ps1"

    # 两种文件共用版本号, 只能按选择的类型和 Unity 构建标识核对.
    foreach ($type in 'Release', 'Monitor') {
        $id = if ($type -eq 'Release') { $releaseId } else { $monitorId }
        $file = Join-Path $output "$($packageName)_$($type)_1.0_7_sample.aab"
        $zip = [IO.Compression.ZipFile]::Open($file, 'Create')
        try {
            $writer = [IO.StreamWriter]::new($zip.CreateEntry('base/assets/bin/Data/boot.config').Open())
            try {
                $writer.WriteLine("build-guid=$id")
            } finally {
                $writer.Dispose()
            }
        } finally {
            $zip.Dispose()
        }
    }

    # 默认升级与观测包升级都保留进度. 只有明确清理且核对成功时允许进入最后一步.
    $expected = @{
        'release' = 'install version guid'
        'monitor' = 'install version guid'
        'clean' = 'install version guid clear'
        'install-failed' = 'install'
        'wrong-version' = 'install version'
        'wrong-build' = 'install version guid'
        'clear-failed' = 'install version guid clear'
        'preview' = ''
        'conflict' = ''
    }
    foreach ($scenario in $expected.Keys) {
        $operations.Clear()
        $options = @{
            LocalFiles = $scenario -ne 'release'
            ClearData = $scenario -notin 'release', 'monitor'
            NoInstall = $scenario -eq 'conflict'
            WhatIf = $scenario -eq 'preview'
        }
        $failed = $false
        try {
            $result = & $entry @options -WarningAction SilentlyContinue 6>$null
        } catch {
            $failed = $true
            if ($scenario -in 'release', 'monitor', 'clean', 'preview') { throw }
        }
        # 即使 pm clear 退出码为 0, 也必须识别 Failed 响应. 任一前置校验失败时都不允许清数据.
        if (($operations -join ' ') -ne $expected[$scenario]) { throw "$scenario 操作顺序错误 $operations." }
        if ($scenario -in 'release', 'monitor', 'clean') {
            if ($result.DataCleared -ne $options.ClearData) { throw "$scenario 数据清理状态不符." }
        } elseif ($scenario -ne 'preview' -and !$failed) {
            throw "$scenario 未报告失败."
        }
    }
    # 移走观测包, 让目录只剩同版本正式包. 即使用户指定清数据, 也必须在打包和安装前中断.
    $operations.Clear()
    $monitorBundle = Join-Path $output "$($packageName)_Monitor_1.0_7_sample.aab"
    Rename-Item -LiteralPath $monitorBundle -NewName 'unrelated.aab'
    try {
        & $entry -LocalFiles -CleanInstall 6>$null
        throw '错误回退到了正式包.'
    } catch {
        if ($_.Exception.Message -notlike '*缺少观测包*' -or $operations.Count) { throw }
    }
    Write-Output "PASS 安装脚本的 $($expected.Count + 1) 种场景."
} finally {
    # 还原进程环境并只清理本次创建的随机测试目录.
    $env:ADB_PATH = $previousAdb
    $resolved = [IO.Path]::GetFullPath($folder)
    if ((Split-Path -Parent $resolved) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        (Split-Path -Leaf $resolved) -match '^AdsInstallTest-[a-f0-9]{32}$' -and (Test-Path -LiteralPath $resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
