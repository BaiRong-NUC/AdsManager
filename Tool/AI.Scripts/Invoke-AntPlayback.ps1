#requires -Version 7.2
<#
.SYNOPSIS
只在 Test-AntAds 创建的独立工程回放实际页面, 将所有第三方广告和采集出口替换为本地平台.
.PARAMETER Stage
本次独立导入的 TMP/Ant 加 8 位随机标识目录.
.PARAMETER UnityEditor
本机 Unity.exe 的路径.
.PARAMETER BuildTarget
Android 或 iOS 编辑器目标.
.PARAMETER DeviceApk
在独立副本额外生成无联网权限的 Android 开发包, 供验证原生屏幕上的 UI.
.PARAMETER GradleHome
设备包使用的可选 Gradle 缓存目录, 不修改全局配置.
.OUTPUTS
逐页检查结果和完整 Unity 日志路径.
#>
param(
    [Parameter(Mandatory)] [string]$Stage,
    [Parameter(Mandatory)] [string]$UnityEditor,
    [Parameter(Mandatory)] [ValidateSet('Android', 'iOS')] [string]$BuildTarget,
    [switch]$DeviceApk,
    [string]$GradleHome
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$stagePath = (Resolve-Path -LiteralPath $Stage).Path
$editor = (Resolve-Path -LiteralPath $UnityEditor).Path
$game = "$stagePath/U/C/A/A"
$sdk = "$stagePath/C#/AdsManager/SDK"
$tests = "$repo/Test/AI.Test/Unity/AntPlayback"

# 只接收脚本生成并通过正式配置检查的隔离副本. 所有修改都落在随机目录中.
if ((Split-Path $stagePath -Parent) -ne (Resolve-Path -LiteralPath "$repo/TMP").Path -or
    (Split-Path $stagePath -Leaf) -notmatch '^Ant[0-9a-f]{8}$' -or
    !(Select-String -LiteralPath "$stagePath/Import.log" -SimpleMatch "QA139 $BuildTarget import PASS" -Quiet)) {
    throw '请先运行 Test-AntAds.ps1, 在已完成校验的临时工程执行回放.'
}
foreach ($folder in @($stagePath, $game, "$game/Assets", "$game/ProjectSettings", $sdk, "$sdk/Runtime")) {
    if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "回放目录存在重解析点 $folder."
    }
}
if ($DeviceApk -and $BuildTarget -ne 'Android') { throw '设备回放仅支持 Android.' }
# 编译出错退出时 Unity 可能留下空锁文件, 以独占读取是否成功判断实际持有状态.
$lockFile = "$game/Temp/UnityLockfile"
if (Test-Path -LiteralPath $lockFile) {
    try {
        [IO.File]::Open($lockFile, 'Open', 'ReadWrite', 'None').Dispose()
    } catch {
        throw "Unity 正在使用回放副本 $game. $_"
    }
}

<#
.SYNOPSIS
只在隔离副本中替换一个已知的平台调用, 代码迁移后缺少锚点时中断回放.
.PARAMETER File
副本内的完整文件路径.
.PARAMETER Old
原调用文本.
.PARAMETER New
本地适配器调用文本, 允许同一副本重复验收.
.OUTPUTS
成功时无输出.
#>
function Set-PlaybackCall([string]$File, [string]$Old, [string]$New) {
    $source = [IO.File]::ReadAllText($File)
    if ($source.Contains($New)) { return }
    if (!$source.Contains($Old)) { throw "回放锚点缺失 $File $Old" }
    [IO.File]::WriteAllText($File, $source.Replace($Old, $New))
}

# 修改副本的公司名、产品名和包名, 与正式游戏的 PlayerPrefs 和 persistentDataPath 隔离.
$settings = "$game/ProjectSettings/ProjectSettings.asset"
$project = [IO.File]::ReadAllText($settings)
$project = $project -replace '(?m)^  companyName: [^\r\n]+', '  companyName: AntOffline'
$project = $project -replace '(?m)^  productName: [^\r\n]+', ("  productName: AntPlacementQA" + $BuildTarget)
$project = $project -replace '(?m)^    Android: com[.]pixel[.]ants[.]colony(?=\r?$)', '    Android: com.pixel.ants.colony.placementqa'
if (!$project.Contains('Android: com.pixel.ants.colony.placementqa')) { throw '独立包名设置失败.' }
[IO.File]::WriteAllText($settings, $project)

# 真实 AdFlow、展示会话与埋点映射仍然运行, Unity 装配时仅切换平台实现并提供两个格式的假单元.
$entry = "$sdk/Runtime/AdsManager.cs"
$platform = "$sdk/Runtime/PlaybackPlatform.cs"
Copy-Item -LiteralPath "$tests/PlaybackPlatform.cs" -Destination $platform -Force
if (!(Test-Path -LiteralPath "$platform.meta")) {
    $guid = [guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllLines("$platform.meta", @('fileFormatVersion: 2', "guid: $guid"))
}
Set-PlaybackCall $entry 'MaxFullScreenPlatform platform = null;' 'PlaybackPlatform platform = null;'
Set-PlaybackCall $entry 'var flowConfig = config.BuildFlowConfig();' ('PlaybackPlatform.Configure(config);' + [Environment]::NewLine + '                var flowConfig = config.BuildFlowConfig();')
foreach ($factory in 'MaxFullScreenPlatform(NextFrameAsync, config.Tracking.UtcNow)', 'MaxSdkPlatform()', 'MaxBannerPlatform()', 'FirebasePlatform()', 'AdjustPlatform()') {
    $source = [IO.File]::ReadAllText($entry)
    if ($source.Contains("new $factory")) { [IO.File]::WriteAllText($entry, $source.Replace("new $factory", 'new PlaybackPlatform()')) }
}
$injected = [IO.File]::ReadAllText($entry)
if ([regex]::Matches($injected, 'new PlaybackPlatform[(][)]').Count -ne 6 -or
    $injected -match 'new (MaxFullScreenPlatform|MaxSdkPlatform|MaxBannerPlatform|FirebasePlatform|AdjustPlatform)[(]') {
    throw '平台装配已变化, 终止执行以免进入厂商接口.'
}

# 保留从商品按钮到 BillingManager 的真实绑定. 只在最终调用商店和网络授时的位置接入本地替身.
$billing = "$game/Assets/AntGame/Resources/BillingManager/BillingManager.cs"
Set-PlaybackCall $billing 'iapManager.InitializePurchasing(allIds);' 'AntPlacementPlayback.RegisterProducts(allIds);'
Set-PlaybackCall $billing 'iapManager.BuyProductID(productId);' 'AntPlacementPlayback.CapturePurchase(productId);'
Set-PlaybackCall "$game/Assets/AntGame/Scripts/Sdk/NetworkLocalClock.cs" 'if (_syncing)' 'if (Application.companyName == "AntOffline" || _syncing)'

# 只在独立副本控制生命计时和每日奖励日期. 保留正式的扣减、跨日重置和轮换算法, 避免运行日期或机器耗时影响断言.
Set-PlaybackCall "$game/Assets/AntGame/Scripts/Core/Economy/LifeService.cs" '(int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()' 'AntPlacementPlayback.LifeTime'
Set-PlaybackCall "$game/Assets/AntGame/Scripts/Sdk/LiveOps/DailyRewardService.cs" 'DateTime.Now' 'AntPlacementPlayback.RewardDay'
foreach ($file in (Get-ChildItem -LiteralPath $tests -Filter 'Ant*.cs' -File)) {
    Copy-Item -LiteralPath $file.FullName -Destination "$game/Assets" -Force
}

# 编辑器模式从真实 LoadingScene 进入游戏, 用例自行退出. 开发 APK 额外从最终清单移除联网权限.
$mode = if ($DeviceApk) { 'Device' } else { 'Play' }
$log = "$stagePath/$mode.log"
$arguments = @('-batchmode', '-nographics', '-silent-crashes', '-disable-analytics', '-noAudio',
    '-buildTarget', $BuildTarget, '-projectPath', ('"' + $game + '"'), '-logFile', ('"' + $log + '"'))
if ($DeviceApk) {
    Copy-Item -LiteralPath "$tests/OfflineDeviceManifest.cs" -Destination "$game/Assets/Editor" -Force
    $arguments += @('-executeMethod', 'Company.LocalBuild.LocalAndroidBuild.BuildDevelopmentApk', '-quit')
} else {
    $arguments += @('-executeMethod', 'AntPlacementPlayback.Run')
}
Write-Output "Ant $BuildTarget $mode $log"
# 设备回放沿用 Unity 的 debug 签名. 为 Java 的本地套接字指定无空格的临时路径.
$launch = [Diagnostics.ProcessStartInfo]::new()
$launch.FileName = $editor
$launch.Arguments = $arguments -join ' '
$launch.WorkingDirectory = $game
$launch.UseShellExecute = $false
$launch.CreateNoWindow = $true
$launch.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
if ($DeviceApk) {
    $temp = [IO.Directory]::CreateDirectory("$stagePath/JavaTemp").FullName
    $launch.EnvironmentVariables['TEMP'] = $temp
    $launch.EnvironmentVariables['TMP'] = $temp
    if ($GradleHome) { $launch.EnvironmentVariables['GRADLE_USER_HOME'] = (Resolve-Path -LiteralPath $GradleHome).Path }
}
$process = [Diagnostics.Process]::Start($launch)
try {
    $process.WaitForExit()
    $exitCode = $process.ExitCode
} finally {
    $process.Dispose()
}
Select-String -LiteralPath $log -Pattern '^ANT_PLAY |ANT_PLAY FAIL|error CS' | ForEach-Object { $_.Line }
if ($exitCode -ne 0 -or (!$DeviceApk -and !(Select-String -LiteralPath $log -SimpleMatch 'ANT_PLAY PASS pages=14' -Quiet))) {
    throw "页面回放或独立构建失败, 见 $log."
}
if ($DeviceApk) {
    # 核对最终合并结果, 不依赖工程设置或中间清单推测隔离状态.
    $apk = Get-ChildItem -LiteralPath "$game/Builds/Android" -Filter '*.apk' -File |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$apk) { throw '独立 APK 缺失.' }
    $tools = Join-Path (Split-Path $editor -Parent) 'Data/PlaybackEngines/AndroidPlayer/SDK/build-tools'
    $aapt = Get-ChildItem -Path "$tools/*/aapt.exe" -File | Sort-Object FullName -Descending | Select-Object -First 1
    $meta = & $aapt.FullName dump badging $apk.FullName
    if ($LASTEXITCODE -ne 0 -or $meta[0] -notlike "package: name='com.pixel.ants.colony.placementqa' *" -or
        ($meta -match 'android[.]permission[.]INTERNET|com[.]google[.]android[.]gms[.]permission[.]AD_ID')) {
        throw '独立 APK 包名或权限检查失败.'
    }
    Write-Output "PASS Android offline APK $($apk.FullName)"
}
