#requires -Version 7.2
<#
.SYNOPSIS
按 Unity 安装顺序下载 AdsManager 依赖的七个官方 UPM 包, 可独立运行.
.PARAMETER Destination
保存 .tgz 的目录. 默认使用当前目录下的 AdsDependencies, 已通过校验的文件直接复用.
.PARAMETER VerifyGoogleOnly
仅校验游戏目录内的 EDM4U 和 Firebase 四件套, 任一包缺失或损坏时立即失败, 全程不下载.
.OUTPUTS
依次返回 EDM4U、Firebase 四件套、MAX 和 Adjust 的本地 .tgz 绝对路径.
#>
param(
    [string]$Destination = (Join-Path (Get-Location).Path 'AdsDependencies'),
    [switch]$VerifyGoogleOnly
)

$ErrorActionPreference = 'Stop'
$absolutePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$folder = if ($VerifyGoogleOnly) {
    (Resolve-Path -LiteralPath $absolutePath).Path
} else {
    [System.IO.Directory]::CreateDirectory($absolutePath).FullName
}

# Firebase 四件套版本一致. MAX 9.7.1 要求 EDM4U 1.2.190, 同时满足 Firebase App 的依赖.
# 每个摘要来自对应版本的官方原始 .tgz, 升级时与 SDK/package.json 一起核对.
$hashes = [ordered]@{
    'com.google.external-dependency-manager-1.2.190.tgz' = '9A326599DAB4E6BCAF13CD267689CEC9E302ABE213929335B3D0F93083B998DE'
    'com.google.firebase.app-13.4.0.tgz' = '461BF3B00E31C1A21971D665405261503348179DF8D4BF6B0424D77A6E72CB89'
    'com.google.firebase.analytics-13.4.0.tgz' = '783554BD15723991C30A439BB36217CDEDF1BB9769EE70F5B63BDAB53DEE7BA3'
    'com.google.firebase.remote-config-13.4.0.tgz' = '464E3EE7F2EC9A122D78E815178AF432DACE2654DF9BE7FEBC33EA3BA896E4C5'
    'com.google.firebase.crashlytics-13.4.0.tgz' = 'D2561B6143507A8CE8A15987192A379A8568C5B81C9780A28318FDF680172418'
    'com.applovin.mediation.ads-9.7.1.tgz' = '0D87D7ED823169B17158CC7264E1833304FB4750619A199B2D070547BCA94D7D'
    'com.adjust.sdk-5.6.0.tgz' = '81220EA32B0B66CD78ADE2757A247AEA11E29BB122C3ABDA95A47610F1F3EB79'
}

foreach ($file in $hashes.Keys) {
    # 游戏可由注册表提供 MAX 和 Adjust, 只读校验时仅核对其余五个本地包.
    if ($VerifyGoogleOnly -and $file -notlike 'com.google.*') { continue }

    # 文件名含版本, 同目录可保留多个 SDK 版本的依赖. 缓存损坏时重新获取该包.
    $archive = Join-Path $folder $file
    if ((Test-Path -LiteralPath $archive -PathType Leaf) -and (Get-FileHash -LiteralPath $archive).Hash -eq $hashes[$file]) {
        Write-Output $archive
        continue
    }

    if ($VerifyGoogleOnly) { throw "缺少 $file 或 SHA-256 校验失败." }

    # MAX 使用 AppLovin 官方注册表, Adjust 使用 OpenUPM, Google 插件从官方 Unity 归档获取.
    $name = $file -replace '-\d+\.\d+\.\d+\.tgz$', ''
    $uri = if ($name -eq 'com.applovin.mediation.ads') {
        "https://unity.packages.applovin.com/$name/-/$file"
    } elseif ($name -eq 'com.adjust.sdk') {
        "https://package.openupm.com/$name/-/$file"
    } else {
        "https://dl.google.com/games/registry/unity/$name/$file"
    }

    # 并发下载各自写临时文件, 仅完整校验通过后替换目标文件. 失败时可再次运行续用其他包.
    $temporary = Join-Path $folder ([guid]::NewGuid().ToString('N') + '.part')
    try {
        Invoke-WebRequest -Uri $uri -OutFile $temporary -MaximumRetryCount 2
        if ((Get-FileHash -LiteralPath $temporary).Hash -ne $hashes[$file]) { throw "$file 的 SHA-256 校验失败." }
        [System.IO.File]::Move($temporary, $archive, $true)
        Write-Output $archive
    } finally {
        if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary }
    }
}
