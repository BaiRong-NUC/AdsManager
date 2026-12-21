#requires -Version 7.2
<#
.SYNOPSIS
导出内置 MAX、EDM4U、Firebase 四件套、Adjust 和传递依赖的 Unity SDK.
.OUTPUTS
返回 TMP 下的完整 SDK ZIP 路径. 解压后由 Unity 从 Packages 识别各内嵌包.
#>
$ErrorActionPreference = 'Stop'
$sdk = (Resolve-Path -LiteralPath "$PSScriptRoot/../../SDK").Path
$manifest = Get-Content -LiteralPath "$sdk/package.json" -Raw | ConvertFrom-Json
$output = [System.IO.Directory]::CreateDirectory((Join-Path $sdk '../TMP')).FullName
$cache = [System.IO.Directory]::CreateDirectory((Join-Path $output 'AdsSdk/PluginSources')).FullName

# 完整 ZIP 与 Git 安装共用官方来源、安装顺序和 SHA-256 校验.
$archives = & "$PSScriptRoot/Get-AdsDependencies.ps1" -Destination $cache

# 每次使用独立暂存目录. 仅在完整包生成成功后替换上次的交付文件.
$runId = [guid]::NewGuid().ToString('N')
$stage = Join-Path $output "AdsSdk-$runId"
$packages = Join-Path $stage 'Packages'
$temporary = "$stage.zip"
$destination = Join-Path $output "AdsManager-$($manifest.version).zip"
try {
    # 使用 Unity 的内嵌包目录, 保留各官方包的清单、原生库、编辑器工具与许可证.
    $versions = @{}
    foreach ($archive in $archives) {
        # 仅去掉 npm 归档最外层的 package 目录, 让每个包的根目录直接包含 package.json.
        $file = Split-Path $archive -Leaf
        $name = $file -replace '-\d+\.\d+\.\d+\.tgz$', ''
        $folder = [System.IO.Directory]::CreateDirectory((Join-Path $packages $name)).FullName
        tar -xzf $archive -C $folder --strip-components 1
        if ($LASTEXITCODE -ne 0) { throw "$file 解压失败." }
        $plugin = Get-Content -LiteralPath "$folder/package.json" -Raw | ConvertFrom-Json
        if ($file -ne "$($plugin.name)-$($plugin.version).tgz") { throw "$file 包清单与预期不符." }
        $versions[$name] = $plugin.version
    }

    # 按包内实际清单核对 SDK 的全部直接依赖, 防止清单升级时沿用旧下载脚本.
    foreach ($dependency in $manifest.dependencies.PSObject.Properties) {
        if ($versions[$dependency.Name] -ne $dependency.Value) { throw "SDK 依赖版本不符 $($dependency.Name)." }
    }

    # 只交付 SDK 清单、说明和运行时, 保留模型、程序集和全部 Unity 元数据.
    $manager = [System.IO.Directory]::CreateDirectory((Join-Path $packages $manifest.name)).FullName
    foreach ($resource in 'package.json', 'README.md', 'CHANGELOG.md', 'Runtime') {
        Copy-Item -LiteralPath "$sdk/$resource", "$sdk/$resource.meta" -Destination $manager -Recurse
    }
    foreach ($required in 'AdsManager.asmdef', 'AdsManager.cs', 'Decision/Model/Resources/AdsManager/model.bytes') {
        if (!(Test-Path -LiteralPath "$manager/Runtime/$required" -PathType Leaf)) { throw "SDK 缺少 $required." }
    }

    # ZIP 只含 SDK 与七个内嵌依赖包, 由 Unity 在导入后生成项目自己的依赖锁文件.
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
}
