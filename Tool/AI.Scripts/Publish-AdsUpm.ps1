#requires -Version 7.2
<#
.SYNOPSIS
从已提交的 SDK 生成轻量 upm 分支与版本标签. 第三方插件由使用者单独安装.
.PARAMETER Push
将 upm 和本次标签一起推送到 origin 配置的各个推送地址. 默认只生成本地引用.
.OUTPUTS
返回发布版本与提交编号. 重试同一版时复用内容相同的提交.
#>
param([switch]$Push)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path

<#
.SYNOPSIS
执行 Git 操作, 任何一步出错即终止本次发布.
.PARAMETER Arguments
传给 Git 的独立参数, 包括子命令、引用和路径.
.OUTPUTS
返回 Git 标准输出, 供调用方读取提交或树对象编号.
#>
function Invoke-ReleaseGit {
    param([string[]]$Arguments)

    $result = & git -C $repo @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git $($Arguments[0]) 失败, 退出码 $LASTEXITCODE." }
    return $result
}

<#
.SYNOPSIS
把发布时生成的 UTF-8 文本直接写入临时 Git 索引, 统一使用 LF.
.PARAMETER Path
文件在发布包内的相对路径.
.PARAMETER Content
要写入的清单、元数据或接入说明.
#>
function Set-PackageText {
    param([string]$Path, [string]$Content)

    # 通过临时文件传入精确字节, 避免 PowerShell 管道自动增加换行或改变编码.
    [System.IO.File]::WriteAllText($textFile, $Content.TrimEnd().ReplaceLineEndings("`n") + "`n")
    $blob = Invoke-ReleaseGit @('hash-object', '-w', '--no-filters', '--', $textFile)
    Invoke-ReleaseGit @('update-index', '--add', '--cacheinfo', "100644,$blob,$Path")
}

# 只发布已提交的 SDK, 通过源码提交取文件, 避免各开发机的换行设置或本地缓存改变发布内容.
$source = Invoke-ReleaseGit @('rev-parse', 'HEAD')
if (Invoke-ReleaseGit @('status', '--porcelain', '--', 'SDK')) { throw '请先提交 SDK 目录中的改动.' }
$manifest = Invoke-ReleaseGit @('show', "${source}:SDK/package.json") | ConvertFrom-Json
$version = $manifest.version
$tag = "v$version"
$branch = 'refs/heads/upm'
$tagRef = "refs/tags/$tag"
Invoke-ReleaseGit @('check-ref-format', $tagRef)
if (Invoke-ReleaseGit @('for-each-ref', '--format=%(worktreepath)', $branch)) {
    throw 'upm 正在工作树中使用, 请在源码分支运行发布脚本.'
}

# 直接沿用 SDK 原始树, 保留运行时、模型、稳定 GUID 和根清单的标准 UPM 依赖.
$temporary = Join-Path ([System.IO.Path]::GetTempPath()) ('AdsUpm-' + [guid]::NewGuid().ToString('N'))
$textFile = "$temporary.txt"
$previousIndex = $env:GIT_INDEX_FILE
try {
    $env:GIT_INDEX_FILE = "$temporary.index"
    Invoke-ReleaseGit @('read-tree', "${source}:SDK")

    # Assets 插件在 UPM 中没有包标识. 让已有插件的项目直接选用同一份 Runtime 子目录.
    # 两个安装入口共用包名、版本和程序集, 只在发布树中生成子目录清单.
    $manifest.PSObject.Properties.Remove('dependencies')
    Set-PackageText -Path 'Runtime/package.json' -Content ($manifest | ConvertTo-Json -Depth 20)
    Set-PackageText -Path 'Runtime/package.json.meta' -Content @'
fileFormatVersion: 2
guid: 8efbf8ef66ac48e0ada7665eb04cf845
TextScriptImporter:
  externalObjects: {}
  userData:
  assetBundleName:
  assetBundleVariant:
'@

    # 使用者可从发布包取到同一份下载脚本. Tools~ 下的辅助文件不参与 Unity 编译.
    $download = Invoke-ReleaseGit @('rev-parse', "${source}:Tool/AI.Scripts/Get-AdsDependencies.ps1")
    Invoke-ReleaseGit @('update-index', '--add', '--cacheinfo', "100644,$download,Tools~/Get-AdsDependencies.ps1")
    $readme = (Invoke-ReleaseGit @('show', "${source}:SDK/README.md")) -join "`n"
    $readme = $readme.Replace('](../Tool/AI.Scripts/Get-AdsDependencies.ps1)', '](Tools~/Get-AdsDependencies.ps1)')
    $readme = $readme.Replace('](../', '](https://gitee.com/BaiRong-NUC/AdsManager/blob/master/')
    Set-PackageText -Path 'README.md' -Content $readme
    $tree = Invoke-ReleaseGit @('write-tree')
} finally {
    # 每次调用使用独立索引, 即使创建发布树失败也恢复开发者原来的暂存区.
    $env:GIT_INDEX_FILE = $previousIndex
    foreach ($file in $textFile, "$temporary.index", "$temporary.index.lock") {
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
    }
}

# 本地没有 upm 时从已获取的远端发布分支续接. 首次发布建立独立历史, 不带入训练和测试目录.
$local = Invoke-ReleaseGit @('for-each-ref', '--format=%(objectname)', $branch)
$parent = $local
if (!$parent) { $parent = Invoke-ReleaseGit @('for-each-ref', '--format=%(objectname)', 'refs/remotes/origin/upm') }
$existing = Invoke-ReleaseGit @('for-each-ref', '--format=%(objectname)', $tagRef)
if ($existing) {
    # 相同版本只允许重试同一份发布, 其他内容必须使用新版本号.
    $commit = Invoke-ReleaseGit @('rev-parse', "${tagRef}^{commit}")
    if ($commit -ne $parent -or $tree -ne (Invoke-ReleaseGit @('rev-parse', "${commit}^{tree}"))) {
        throw "$tag 已有其他发布内容或已非最新版本, 请检查 SDK/package.json 中的版本号."
    }
    if (!$local) { Invoke-ReleaseGit @('branch', 'upm', $commit) }
} else {
    $arguments = @('commit-tree', $tree, '-m', "📦 release(UPM): 发布 AdsManager $version 依赖版",
        '-m', "从源码提交 $source 发布 SDK、模型与官方依赖下载脚本. 已在 Assets 安装插件的项目可直接引用 Runtime 子目录.")
    if ($parent) { $arguments += @('-p', $parent) }
    $commit = Invoke-ReleaseGit $arguments

    # 分支与标签在同一次引用事务中写入. 并发发布或标签已存在时整批失败.
    $branchChange = if ($local) { "update $branch $commit $local" } else { "create $branch $commit" }
    # update-ref 要求 LF 分隔命令. 直接写标准输入, 避免 Windows 管道自动追加 CR.
    $start = [System.Diagnostics.ProcessStartInfo]::new('git', 'update-ref --stdin')
    $start.WorkingDirectory = $repo
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.StandardInputEncoding = [System.Text.UTF8Encoding]::new($false)
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.Write("$branchChange`ncreate $tagRef $commit`n")
        $process.StandardInput.Close()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw '写入本地发布分支及标签失败, 请重新检查引用.' }
    } finally {
        $process.Dispose()
    }
}
Write-Output "upm $tag $commit"

# 每个远端原子更新分支与版本, 任一地址推送失败时可用同一命令恢复.
if ($Push) {
    Invoke-ReleaseGit @('push', '--atomic', 'origin', "${commit}:$branch", "${commit}:$tagRef")
}
