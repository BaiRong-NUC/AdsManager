#requires -Version 7.2
<#
.SYNOPSIS
导出内置 MAX、Firebase Analytics 和传递依赖的 Unity SDK.
.OUTPUTS
返回 TMP 下的完整 SDK ZIP 路径. 解压后由 Unity 从 Packages 识别各内嵌包.
#>
$ErrorActionPreference = 'Stop'
$sdk = (Resolve-Path -LiteralPath "$PSScriptRoot/../../SDK").Path
$manifest = Get-Content -LiteralPath "$sdk/package.json" -Raw | ConvertFrom-Json
$output = [System.IO.Directory]::CreateDirectory((Join-Path $sdk '../TMP')).FullName
$cache = [System.IO.Directory]::CreateDirectory((Join-Path $output 'AdsSdk/PluginSources')).FullName

# 两项直接依赖以 SDK 清单为准. Firebase App 与 Analytics 同版, EDM4U 采用 MAX 要求的较高版本.
$max = 'com.applovin.mediation.ads'
$analytics = 'com.google.firebase.analytics'
$versions = [ordered]@{
    $max = $manifest.dependencies.$max
    $analytics = $manifest.dependencies.$analytics
    'com.google.firebase.app' = $manifest.dependencies.$analytics
    'com.google.external-dependency-manager' = '1.2.190'
}

# 固定官方原始压缩包的摘要. 升级版本时重新核对传递依赖和下载内容.
$hashes = @{
    'com.applovin.mediation.ads-9.7.1.tgz' = '0D87D7ED823169B17158CC7264E1833304FB4750619A199B2D070547BCA94D7D'
    'com.google.firebase.analytics-13.4.0.tgz' = '783554BD15723991C30A439BB36217CDEDF1BB9769EE70F5B63BDAB53DEE7BA3'
    'com.google.firebase.app-13.4.0.tgz' = '461BF3B00E31C1A21971D665405261503348179DF8D4BF6B0424D77A6E72CB89'
    'com.google.external-dependency-manager-1.2.190.tgz' = '9A326599DAB4E6BCAF13CD267689CEC9E302ABE213929335B3D0F93083B998DE'
}

# 每次使用独立暂存目录. 仅在完整包生成成功后替换上次的交付文件.
$runId = [guid]::NewGuid().ToString('N')
$download = Join-Path $cache "$runId.tgz"
$stage = Join-Path $output "AdsSdk-$runId"
$packages = Join-Path $stage 'Packages'
$temporary = "$stage.zip"
$destination = Join-Path $output "AdsManager-$($manifest.version).zip"
try {
    # 使用 Unity 的内嵌包目录, 保留各官方包的清单、原生库、编辑器工具与许可证.
    foreach ($name in $versions.Keys) {
        $file = "$name-$($versions[$name]).tgz"
        $archive = Join-Path $cache $file
        if (!$hashes.ContainsKey($file)) { throw "缺少 $file 的官方包校验值." }

        # 只有摘要一致的本地缓存才可直接打包. 下载中断时保留原缓存供下次重新检查.
        if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive).Hash -ne $hashes[$file]) {
            $uri = if ($name -eq $max) {
                "https://unity.packages.applovin.com/$name/-/$file"
            } else {
                "https://dl.google.com/games/registry/unity/$name/$file"
            }
            Invoke-WebRequest -Uri $uri -OutFile $download
            if ((Get-FileHash -LiteralPath $download).Hash -ne $hashes[$file]) { throw "$file 下载校验失败." }
            [System.IO.File]::Move($download, $archive, $true)
        }

        # 仅去掉 npm 归档最外层的 package 目录, 让每个包的根目录直接包含 package.json.
        $folder = [System.IO.Directory]::CreateDirectory((Join-Path $packages $name)).FullName
        tar -xzf $archive -C $folder --strip-components 1
        if ($LASTEXITCODE -ne 0) { throw "$file 解压失败." }
        $plugin = Get-Content -LiteralPath "$folder/package.json" -Raw | ConvertFrom-Json
        if ($plugin.name -ne $name -or $plugin.version -ne $versions[$name]) { throw "$file 包清单与预期不符." }
    }

    # 只交付 SDK 清单、说明和运行时, 保留模型、程序集和全部 Unity 元数据.
    $manager = [System.IO.Directory]::CreateDirectory((Join-Path $packages $manifest.name)).FullName
    foreach ($resource in 'package.json', 'README.md', 'CHANGELOG.md', 'Runtime') {
        Copy-Item -LiteralPath "$sdk/$resource", "$sdk/$resource.meta" -Destination $manager -Recurse
    }
    foreach ($required in 'AdsManager.asmdef', 'AdsManager.cs', 'Decision/Model/Resources/AdsManager/model.bytes') {
        if (!(Test-Path -LiteralPath "$manager/Runtime/$required" -PathType Leaf)) { throw "SDK 缺少 $required." }
    }

    # ZIP 只含五个内嵌包, 由 Unity 在导入后生成项目自己的依赖锁文件.
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $temporary)
    [System.IO.File]::Move($temporary, $destination, $true)
    Write-Output $destination
} finally {
    # 只清理本次在 TMP 下生成的临时路径, 不处理其他打包任务的文件.
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if ((Split-Path $resolved -Parent) -eq $output -and (Split-Path $resolved -Leaf) -eq "AdsSdk-$runId") {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
}
