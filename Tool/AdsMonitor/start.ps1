#Requires -Version 5.1
<#
.SYNOPSIS
启动 AdsManager SDK 本机观测台. 已有相同端口的实例时直接打开它.
.PARAMETER Port
本机端口, 默认 18766. 兼容原入口的 --port.
.PARAMETER NoBrowser
只启动服务. 兼容原入口的 --no-browser.
.PARAMETER Archive
可选归档目录. 相对路径按脚本目录解析, 兼容原入口的 --archive.
.PARAMETER Options
原入口的双连字符参数, 直接交给 Scripts/monitor.py 解析.
.OUTPUTS
观测台地址、归档位置以及服务退出状态.
.EXAMPLE
.\start.ps1 -Port 18767 -NoBrowser
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateRange(1, 65535)][int]$Port = 18766,
    [Alias('no-browser')][switch]$NoBrowser,
    [string]$Archive,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Options
)
$ErrorActionPreference = 'Stop'

# 项目已配置解释器时优先使用. 依次检查系统 Python 和 Windows Python Launcher.
$localPython = Join-Path $PSScriptRoot '../../TMP/EcpmEnv/Scripts/python.exe'
$candidates = @($localPython)
foreach ($name in 'python.exe', 'py.exe') {
    $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $candidates += $command.Source }
}
$interpreter = $null
foreach ($candidate in $candidates) {
    if (!(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
    $prefix = @()
    if ([IO.Path]::GetFileName($candidate) -eq 'py.exe') { $prefix = @('-3') }
    try {
        & $candidate @prefix -B -c 'import sys; sys.exit(sys.version_info < (3, 10))' 2>$null
        if ($LASTEXITCODE -eq 0) {
            $interpreter = $candidate
            break
        }
    } catch {
        Write-Verbose "解释器不可用, 继续检查下一个候选. $candidate"
    }
}
if (!$interpreter) { throw '请安装 Python 3.10 或更高版本, 或配置仓库 TMP/EcpmEnv 虚拟环境.' }

# 以绝对路径调用, 可从资源管理器或任意工作目录启动. 参数只影响本次进程.
$arguments = $prefix + @('-X', 'utf8', '-B', (Join-Path $PSScriptRoot 'Scripts/monitor.py'), '--port', [string]$Port)
if ($NoBrowser) { $arguments += '--no-browser' }
if ($Archive) {
    if (![IO.Path]::IsPathRooted($Archive)) { $Archive = Join-Path $PSScriptRoot $Archive }
    $arguments += @('--archive', $Archive)
}
Push-Location -LiteralPath $PSScriptRoot
try {
    & $interpreter @arguments @Options
    if ($LASTEXITCODE -ne 0) { throw "启动广告观测台失败, 退出码 $LASTEXITCODE." }
} finally {
    Pop-Location
}
