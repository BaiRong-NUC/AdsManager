#requires -Version 7.2
<#
.SYNOPSIS
用独立的空 Library 副本验收 Ant 接入的本地 AdsManager, 只运行编辑器脚本和内存后端.
.PARAMETER AntProject
包含 Assets、Packages 和 ProjectSettings 的 Ant 工程根目录.
.PARAMETER UnityEditor
已安装目标平台模块的 Unity.exe 路径.
.PARAMETER BuildTarget
需要实际导入的平台. Android 还会执行 EDM4U 并核对 Gradle, iOS 只校验编辑器导入和依赖声明.
.PARAMETER PlayPlacements
正式配置核对通过后在同一独立副本执行跨平台假梯度与 14 处实际页面回放.
.PARAMETER DeviceApk
额外生成独立包名、无联网权限的 Android 回放 APK. 只在 Android 目标上使用.
.PARAMETER GradleHome
可选的本机 Android 构建缓存, 只用于独立设备包.
.OUTPUTS
隔离目录、校验日志和依赖结果. 失败时保留现场, 原始游戏工程只读.
#>
param(
    [Parameter(Mandatory)] [string]$AntProject,
    [Parameter(Mandatory)] [string]$UnityEditor,
    [ValidateSet('Android', 'iOS')] [string]$BuildTarget = 'Android',
    [switch]$PlayPlacements,
    [switch]$DeviceApk,
    [string]$GradleHome
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$source = (Resolve-Path -LiteralPath $AntProject).Path
$editor = (Resolve-Path -LiteralPath $UnityEditor).Path
$sdk = (Get-Content -LiteralPath "$repo/SDK/package.json" -Raw | ConvertFrom-Json -AsHashtable)

<#
.SYNOPSIS
核对 Ant 清单和锁文件, 防止导入时被 Unity 自动修复的旧锁漏检.
.PARAMETER Project
当前要核对的源工程或隔离副本.
.PARAMETER SdkPath
该工程实际应指向的 SDK 根目录.
.OUTPUTS
成功时无输出, 失败时报告不符的包名.
#>
function Test-AntPackageLock([string]$Project, [string]$SdkPath) {
    # 宿主直接声明本地根包. 子依赖必须与 SDK 的版本声明一致.
    $manifest = (Get-Content -LiteralPath "$Project/Packages/manifest.json" -Raw | ConvertFrom-Json -AsHashtable).dependencies
    $locked = (Get-Content -LiteralPath "$Project/Packages/packages-lock.json" -Raw | ConvertFrom-Json -AsHashtable).dependencies
    $manager = $locked[$sdk.name]
    $location = $manifest[$sdk.name]
    if ($location -notlike 'file:*' -or $manager.source -ne 'local' -or $manager.version -ne $location) {
        throw 'Ant 未锁定 AdsManager 本地包.'
    }
    $resolved = (Resolve-Path -LiteralPath (Join-Path "$Project/Packages" $location.Substring(5))).Path
    if ($resolved -ne (Resolve-Path -LiteralPath $SdkPath).Path -or $manager.dependencies.Count -ne 7 -or $sdk.dependencies.Count -ne 7) {
        throw 'SDK 目录或依赖数量错误.'
    }

    # 五个 Google 包从版本受控的 tgz 读取. MAX 和 Adjust 由注册表间接引入.
    foreach ($name in $sdk.dependencies.Keys) {
        $version = $sdk.dependencies[$name]
        $item = $locked[$name]
        if ($manager.dependencies[$name] -ne $version) { throw "SDK 锁定版本不符 $name." }
        if ($name -like 'com.google.*') {
            $file = "file:../GooglePackages/$name-$version.tgz"
            if ($item.source -ne 'local-tarball' -or $item.version -ne $file -or $manifest[$name] -ne $file) {
                throw "本地依赖来源不符 $name."
            }
        } elseif ($item.source -ne 'registry' -or $item.version -ne $version -or $item.depth -ne 1) {
            throw "注册表依赖不符 $name."
        }
    }
}

<#
.SYNOPSIS
核对聚合网络在双端的声明以及 Android 实际解析出的依赖与仓库.
.PARAMETER Project
隔离验收工程.
.OUTPUTS
成功时无输出, 失败时报告缺失的网络或依赖.
#>
function Test-AntMediation([string]$Project) {
    # 以每个网络自己的 XML 为准, 同时覆盖 iOS 的 CocoaPods 与 Swift Package 声明.
    $networks = @(Get-ChildItem -LiteralPath "$Project/Assets/MaxSdk/Mediation" -Recurse -File -Filter 'Dependencies.xml')
    if ($networks.Count -ne 18) { throw 'MAX 聚合网络应为 18 组.' }
    $gradle = Get-Content -LiteralPath "$Project/Assets/Plugins/Android/mainTemplate.gradle" -Raw
    $settings = Get-Content -LiteralPath "$Project/Assets/Plugins/Android/settingsTemplate.gradle" -Raw
    $resolved = Get-Content -LiteralPath "$Project/ProjectSettings/AndroidResolverDependencies.xml" -Raw
    foreach ($network in $networks) {
        $xml = [xml](Get-Content -LiteralPath $network.FullName -Raw)
        $android = $xml.SelectNodes('//androidPackage[@spec]')
        if (!$android.Count -or !$xml.SelectSingleNode('//iosPod[@name] | //remoteSwiftPackage[@url]')) {
            throw "网络声明不完整 $($network.FullName)."
        }
        foreach ($entry in $android) {
            if (!$gradle.Contains($entry.spec) -or !$resolved.Contains($entry.spec)) { throw "未解析 $($entry.spec)." }
            foreach ($url in $entry.repositories.repository) {
                if ($url -and !$settings.Contains($url)) { throw "缺少仓库 $url." }
            }
        }
    }

    # UMP 由游戏独立声明, MAX 核心由 UPM 负责. 检查模板可以发现重复导入或迁移漏项.
    if ([regex]::Matches($gradle, 'com\.applovin\.mediation:').Count -ne 18 -or
        [regex]::Matches($gradle, 'com\.google\.android\.ump:user-messaging-platform:4\.0\.0').Count -ne 1) {
        throw 'Android 聚合适配器或 UMP 数量不符.'
    }
}

# 只读检查原始文件, 避免空缓存解析过程中自动覆盖错误的本地配置.
Test-AntPackageLock $source "$repo/SDK"
$verified = @(& "$PSScriptRoot/Get-AdsDependencies.ps1" -Destination "$source/GooglePackages" -VerifyGoogleOnly)
if ($verified.Count -ne 5) { throw 'Google 本地归档数量不符.' }
$gameFiles = Get-ChildItem -LiteralPath "$source/Assets/AntGame" -Recurse -File -Filter '*.cs'
$code = ($gameFiles | ForEach-Object { [IO.File]::ReadAllText($_.FullName) }) -join [Environment]::NewLine
$scene = Get-Content -LiteralPath "$source/Assets/AntGame/Scenes/LoadingScene.unity" -Raw
if ($scene -match 'CommonSdkManager|AdjustCallback' -or $code -match 'LegacyMax|ApplovinSDKManager|RewardedAdsManager|InterstitialAdsManager|BannerAdsManager|AntAdsStartup' -or
    [regex]::Matches($code, 'AdsManager\.Init\(').Count -ne 1 -or
    [regex]::Matches($code, 'AntAdsService\.Current\.ShowRewarded\(').Count -ne 10 -or
    [regex]::Matches($code, 'AntAdsService\.Current\.ShowInterstitial\(').Count -ne 4) {
    throw '旧启动链路仍存在或广告调用点未完整迁移.'
}

# 维持 Ant 的相对目录层级, 副本不含原工程的 Library 和预编译缓存.
$stage = Join-Path $repo ('TMP/Ant' + [guid]::NewGuid().ToString('N').Substring(0, 8))
if (Test-Path -LiteralPath $stage) { throw "校验目录已存在 $stage." }
$game = "$stage/U/C/A/A"
$sdkCopy = "$stage/C#/AdsManager/SDK"
Write-Output "Ant $BuildTarget $stage"
foreach ($folder in 'Assets', 'Packages', 'ProjectSettings', 'GooglePackages') {
    robocopy "$source/$folder" "$game/$folder" /E /R:1 /W:1 /XJ /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "复制 $folder 失败." }
}
robocopy "$repo/SDK" $sdkCopy /E /R:1 /W:1 /XJ /NFL /NDL /NJH /NJS /NP
if ($LASTEXITCODE -ge 8) { throw '复制 SDK 失败.' }
Copy-Item -LiteralPath "$repo/Test/AI.Test/Unity/AntAdsImportCheck.cs" -Destination "$game/Assets/Editor/AntAdsImportCheck.cs"
# 让宿主实际配置与离线模型回放使用同一份预期表, 测试文件只复制到独立工程.
Copy-Item -LiteralPath "$repo/Test/AI.Test/Unity/AntInterstitialFixture.cs" -Destination "$game/Assets/AntInterstitialFixture.cs"
Copy-Item -LiteralPath "$repo/Test/AI.Test/Unity/AntHostCheck.cs" -Destination "$game/Assets/AntHostCheck.cs"
# 在同一临时程序集回放 Ant 的宿主特征, 活动存档只写入隔离工程的 Library.
Copy-Item -LiteralPath "$repo/Test/AI.Test/Unity/AntFeaturesCheck.cs" -Destination "$game/Assets/AntFeaturesCheck.cs"
Test-AntPackageLock $game $sdkCopy

# 仅在副本执行编辑器验收, 日志需包含本次目标平台的方法结束标记.
$log = "$stage/Import.log"
$arguments = @('-batchmode', '-nographics', '-silent-crashes', '-disable-analytics', '-noAudio',
    '-buildTarget', $BuildTarget, '-projectPath', ('"' + $game + '"'), '-logFile', ('"' + $log + '"'),
    '-executeMethod', 'AntAdsImportCheck.Execute', '-quit')
$process = Start-Process -FilePath $editor -WindowStyle Hidden -ArgumentList $arguments -Wait -PassThru
if ($process.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -SimpleMatch "QA139 $BuildTarget import PASS" -Quiet)) {
    throw "Unity 验收失败, 见 $log."
}
if (Select-String -LiteralPath $log -Pattern 'GUID .*(MaxSdk|Firebase|Adjust|AdsManager|Mediation|/Sdk/).*conflicts with' -Quiet) {
    throw "广告相关 GUID 冲突, 见 $log."
}
Test-AntPackageLock $game $sdkCopy
Test-AntMediation $game

# 编译清单必须收录当前所有 SDK 源码, 避免漏交文件或只引用过期 DLL.
$response = Get-ChildItem -Path "$game/Library/Bee/artifacts/*/AdsManager.rsp" -File |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
$compiled = Get-Content -LiteralPath $response.FullName -Raw
$files = @(Get-ChildItem -LiteralPath "$sdkCopy/Runtime" -Recurse -File -Filter '*.cs')
foreach ($file in $files) {
    if (!$compiled.Contains($file.FullName.Replace('\', '/')) -or !(Test-Path -LiteralPath ($file.FullName + '.meta'))) {
        throw "SDK 缺少源码或元数据 $($file.Name)."
    }
}
Select-String -LiteralPath $log -Pattern '^QA139 ' | ForEach-Object { $_.Line }
Write-Output "PASS $BuildTarget, SDK sources=$($files.Count), UPM=7, SHA256=5, MAX=18, Ant=4+10."

# 原始插件、模型和游戏配置已经检查完毕, 到这一步才允许修改副本里的平台实现.
if ($PlayPlacements -or $DeviceApk) {
    $play = @{ Stage = $stage; UnityEditor = $editor; BuildTarget = $BuildTarget }
    & "$PSScriptRoot/Invoke-AntPlayback.ps1" @play
    if ($DeviceApk) {
        & "$PSScriptRoot/Invoke-AntPlayback.ps1" @play -DeviceApk -GradleHome $GradleHome
    }
}
exit 0
