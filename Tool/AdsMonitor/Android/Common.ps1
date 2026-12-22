#Requires -Version 5.1
# 构建和安装共用的本机 Android 工具链. 只在调用脚本的作用域内加载.

<#
.SYNOPSIS
解析文件或目录的本机绝对路径. 相对路径以调用者的当前目录为基准.
.PARAMETER Path
调用者传入的文件或目录.
.OUTPUTS
存在的文件系统路径.
#>
function Resolve-AdsLocalPath {
    param([Parameter(Mandatory)][string]$Path)
    return (Resolve-Path -LiteralPath $Path -ErrorAction Stop).ProviderPath
}

<#
.SYNOPSIS
从 Unity 工程定位与版本匹配的编辑器、Android 模块及正式签名文件.
.PARAMETER ProjectPath
工程根目录. 默认使用 ADS_MONITOR_PROJECT, 本机未设置时选用 Ant.
.PARAMETER UnityEditor
可覆盖自动搜索结果的 Unity.exe 路径.
.PARAMETER SigningConfig
签名 JSON 文件路径. 默认读取工程内的 BuildConfig/AndroidSigning.json.
.OUTPUTS
包含工程、包名、版本、工具位置和签名文件路径的对象, 不含口令.
#>
function Get-AdsAndroidProject {
    param([string]$ProjectPath, [string]$UnityEditor, [string]$SigningConfig)

    # 从游戏工程确认 Unity 版本, 仅选择对应安装目录, 防止误升级工程.
    if (!$ProjectPath) { $ProjectPath = $env:ADS_MONITOR_PROJECT }
    if (!$ProjectPath) { $ProjectPath = 'D:\Unity\UnityCode\Ant\Ant' }
    if (!(Test-Path -LiteralPath "$ProjectPath/ProjectSettings/ProjectVersion.txt" -PathType Leaf)) {
        throw '找不到 Unity 工程. 请使用 -ProjectPath 指定包含 Assets、Packages 和 ProjectSettings 的目录.'
    }
    $project = Resolve-AdsLocalPath $ProjectPath
    $versionFile = [IO.File]::ReadAllText("$project/ProjectSettings/ProjectVersion.txt")
    if ($versionFile -notmatch '(?m)^m_EditorVersion:\s*([\w.]+)') { throw '无法确定 Unity 版本.' }
    $unityVersion = $Matches[1]
    if (!$UnityEditor) { $UnityEditor = $env:UNITY_EDITOR_PATH }
    if (!$UnityEditor) {
        $locations = @(
            "D:/Unity/UnityEditor/$unityVersion/Editor/Unity.exe"
            "$env:ProgramFiles/Unity/Hub/Editor/$unityVersion/Editor/Unity.exe"
            "${env:ProgramFiles(x86)}/Unity/Hub/Editor/$unityVersion/Editor/Unity.exe"
        )
        $UnityEditor = $locations | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (!$UnityEditor) { throw "缺少 Unity $unityVersion. 请通过 -UnityEditor 指定 Unity.exe." }
    $editor = Resolve-AdsLocalPath $UnityEditor
    $player = Join-Path (Split-Path -Parent $editor) 'Data/PlaybackEngines/AndroidPlayer'
    $jdk = Join-Path $player 'OpenJDK/bin'
    $tool = Get-ChildItem -LiteralPath "$player/Tools" -Filter 'bundletool-all-*.jar' -File |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$tool -or !(Test-Path -LiteralPath "$jdk/java.exe") -or !(Test-Path -LiteralPath "$jdk/jarsigner.exe")) {
        throw "请在 Unity Hub 安装 $unityVersion 对应的 Android Build Support 和 OpenJDK."
    }

    # 读取可在 AAB 清单中复核的关键字段. 展示名称不参与文件或设备选择.
    $settings = [IO.File]::ReadAllText("$project/ProjectSettings/ProjectSettings.asset")
    if ($settings -notmatch '(?m)^  applicationIdentifier:\s*\r?\n(?:    [^\r\n]*\r?\n)*?    Android:\s*([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+)[ \t]*\r?$') {
        throw 'ProjectSettings 中缺少有效的 Android applicationIdentifier.'
    }
    $package = $Matches[1]
    if ($settings -notmatch '(?m)^  AndroidBundleVersionCode: (\d+)') { throw '缺少 AndroidBundleVersionCode.' }
    $code = [long]$Matches[1]
    if ($settings -notmatch '(?m)^  bundleVersion: (.+)$') { throw '缺少 bundleVersion.' }
    $version = $Matches[1].Trim().Trim('"', "'")

    # 签名库相对路径按游戏工程根目录解析, 与宿主的本地签名配置一致.
    if (!$SigningConfig) { $SigningConfig = Join-Path $project 'BuildConfig/AndroidSigning.json' }
    $config = Resolve-AdsLocalPath $SigningConfig
    $signing = Read-AdsSigningConfig $config
    $store = $signing.keystorePath
    if (![IO.Path]::IsPathRooted($store)) { $store = Join-Path $project $store }
    $store = Resolve-AdsLocalPath $store
    if (!(Test-Path -LiteralPath $store -PathType Leaf)) { throw '正式签名库必须是文件.' }
    # 部分宿主只在 PlayerSettings 填写正式别名, 保留了原 JSON 模板中的示例文字.
    # 仅当模板对应工程声明的同一密钥库时才读取项目别名, 显式配置始终优先.
    $aliasName = $signing.keyAlias
    $templateAlias = $aliasName -match '^你的.*Alias$'
    if ($templateAlias) {
        $projectKey = [regex]::Match($settings, '(?m)^  AndroidKeystoreName: (.+)$').Groups[1].Value.Trim().Trim("'", '"')
        $projectKey = $projectKey -replace '^\{inproject\}:\s*', ''
        if (![IO.Path]::IsPathRooted($projectKey)) { $projectKey = Join-Path $project $projectKey }
        $aliasName = [regex]::Match($settings, '(?m)^  AndroidKeyaliasName: (.+)$').Groups[1].Value.Trim().Trim("'", '"')
        if (!$aliasName -or [IO.Path]::GetFullPath($projectKey) -ne $store) {
            throw '请在 AndroidSigning.json 填写对应正式密钥库的 keyAlias.'
        }
    }
    return [pscustomobject]@{
        Root = $project
        Package = $package
        Version = $version
        Code = $code
        UnityVersion = $unityVersion
        Editor = $editor
        Player = $player
        Java = Join-Path $jdk 'java.exe'
        JarSigner = Join-Path $jdk 'jarsigner.exe'
        Bundletool = $tool.FullName
        SigningConfig = $config
        Keystore = $store
        KeyAlias = $aliasName
        UseStorePassword = $templateAlias -and $signing.keyAliasPassword -match '^你的'
    }
}

<#
.SYNOPSIS
检查签名字段. 解析失败时隐藏可能包含凭据的 JSON 错误上下文.
.PARAMETER Config
签名配置文件的绝对路径.
.OUTPUTS
仅供当前签名操作使用的配置对象.
#>
function Read-AdsSigningConfig {
    param([Parameter(Mandatory)][string]$Config)
    try {
        $settings = [IO.File]::ReadAllText($Config) | ConvertFrom-Json -ErrorAction Stop
    } catch {
        throw '无法读取 Android 签名配置, 请检查文件与 JSON 格式.'
    }
    foreach ($name in 'keystorePath', 'keyAlias', 'keystorePassword', 'keyAliasPassword') {
        $value = $settings.$name
        if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value -match '[\r\n]') {
            throw "Android 签名配置中的 $name 缺失或格式无效."
        }
    }
    return $settings
}

<#
.SYNOPSIS
在耗时的 Unity 导入之前核对工程配置中的签名库和密钥别名.
.PARAMETER Context
项目对应的 JDK、正式签名位置和别名.
.OUTPUTS
成功时无输出. 找不到私钥条目或使用了 Android 默认调试证书时中止构建.
#>
function Test-AdsReleaseSigning {
    param($Context)
    $keytool = Join-Path (Split-Path -Parent $Context.Java) 'keytool.exe'
    $signing = Read-AdsSigningConfig $Context.SigningConfig
    $variable = 'ADS_MONITOR_CHECK_' + [Guid]::NewGuid().ToString('N')
    try {
        # 通过临时进程环境传递库口令, 避免日志和进程命令行暴露凭据.
        [Environment]::SetEnvironmentVariable($variable, $signing.keystorePassword, 'Process')
        $options = @('-J-Duser.language=en', '-list', '-v', '-keystore', $Context.Keystore,
                     '-storepass:env', $variable, '-alias', $Context.KeyAlias)
        $result = Invoke-AdsAndroidCommand $keytool $options '正式签名预检'
        if ($result -notmatch 'PrivateKeyEntry' -or $result -match '(?i)CN=Android Debug(?:,|\s*$)') {
            throw '请为当前游戏配置有效的正式签名私钥.'
        }
    } finally {
        [Environment]::SetEnvironmentVariable($variable, $null, 'Process')
    }
}

<#
.SYNOPSIS
用独立参数执行 Android 或 JDK 工具并检查退出码, 兼容 Windows PowerShell 5.1 的标准错误流.
.PARAMETER Program
程序完整路径.
.PARAMETER Arguments
逐项传入的参数, 敏感口令不得放入命令行.
.PARAMETER Task
执行失败时显示的操作名称.
.OUTPUTS
成功时返回工具输出的文本. 失败时抛出包含退出码和末尾诊断的异常.
#>
function Invoke-AdsAndroidCommand {
    param([string]$Program, [string[]]$Arguments, [string]$Task)
    $originalPreference = $ErrorActionPreference
    try {
        # Java 工具也会把成功提示写入 stderr. 以进程退出码判断, 同时保留实际失败原因.
        $ErrorActionPreference = 'Continue'
        $PSNativeCommandUseErrorActionPreference = $false
        $lines = @(& $Program @Arguments 2>&1 | ForEach-Object { [string]$_ })
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $originalPreference
    }
    $lines = @($lines | Where-Object { $_ -notmatch '^Picked up (?:_JAVA_OPTIONS|JAVA_TOOL_OPTIONS|JDK_JAVA_OPTIONS):' })
    if ($code -ne 0) {
        $summary = ($lines | Select-Object -First 12) -join [Environment]::NewLine
        throw "$Task 失败, 退出码 $code. $summary"
    }
    return ($lines -join [Environment]::NewLine)
}

<#
.SYNOPSIS
确认 AAB 完整、签名属于工程指定别名且清单为可发布的正式配置.
.PARAMETER Context
Get-AdsAndroidProject 返回的工具链与签名位置.
.PARAMETER Aab
待验证的实际 AAB 路径.
.OUTPUTS
经过核验的包名、版本名和版本号. 供安装后与设备信息比对.
#>
function Get-AdsReleaseBundle {
    param($Context, [string]$Aab)
    Write-Information '正在校验 AAB、正式签名及 Android 清单…' -InformationAction Continue
    $tool = @('-jar', $Context.Bundletool)
    $null = Invoke-AdsAndroidCommand $Context.Java ($tool + @('validate', "--bundle=$Aab")) 'AAB 结构校验'

    # jarsigner 只从本轮进程环境读取口令, 严格模式同时验证内容和签名别名.
    $variable = 'ADS_MONITOR_SIGN_' + [Guid]::NewGuid().ToString('N')
    $signing = Read-AdsSigningConfig $Context.SigningConfig
    try {
        [Environment]::SetEnvironmentVariable($variable, $signing.keystorePassword, 'Process')
        $verify = @('-J-Duser.language=en', '-verify', '-strict', '-keystore', $Context.Keystore,
                    '-storepass:env', $variable, $Aab, $Context.KeyAlias)
        $null = Invoke-AdsAndroidCommand $Context.JarSigner $verify 'AAB 签名校验'
    } finally {
        [Environment]::SetEnvironmentVariable($variable, $null, 'Process')
    }

    # 只有包名相符、非调试且非 testOnly 的 Android 包才能进入安装流程.
    $dump = $tool + @('dump', 'manifest', "--bundle=$Aab", '--module=base')
    $manifestText = Invoke-AdsAndroidCommand $Context.Java $dump '清单读取'
    $manifest = [xml]$manifestText
    $android = 'http://schemas.android.com/apk/res/android'
    $root = $manifest.DocumentElement
    $app = $root.SelectSingleNode('application')
    if (!$app -or $root.GetAttribute('package') -cne $Context.Package) {
        throw "AAB 与当前工程包名 $($Context.Package) 不符, 请核对 -ProjectPath 和 -Aab."
    }
    if ($app.GetAttribute('debuggable', $android) -in 'true','1' -or $app.GetAttribute('testOnly', $android) -in 'true','1') {
        throw '检测到调试包或仅测试包, 需要正式 Release AAB.'
    }
    $code = $root.GetAttribute('versionCode', $android)
    if ($code -notmatch '^[1-9][0-9]*$') { throw 'AAB 中的 versionCode 无效.' }
    return [pscustomobject]@{
        Package = $Context.Package
        Version = $root.GetAttribute('versionName', $android)
        Code = [long]$code
    }
}
