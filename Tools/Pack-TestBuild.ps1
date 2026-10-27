param(
    [Parameter(Mandatory = $true)][string] $SourceDirectory,
    [Parameter(Mandatory = $true)][string] $RuntimeInstallerPath,
    [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $workspace 'artifacts/test-packages' }
$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$installer = (Resolve-Path -LiteralPath $RuntimeInstallerPath).Path
$exe = Join-Path $source 'GenShin_Launcher_Plus.exe'
if (!(Test-Path -LiteralPath $exe)) { throw 'Missing published apphost.' }
$runtimeConfig = Get-Content -LiteralPath (Join-Path $source 'GenShin_Launcher_Plus.runtimeconfig.json') -Raw | ConvertFrom-Json
$frameworks = $runtimeConfig.runtimeOptions.includedFrameworks
if (!$frameworks -or !(Test-Path -LiteralPath (Join-Path $source 'coreclr.dll'))) { throw 'A self-contained payload is required.' }
$signature = Get-AuthenticodeSignature -LiteralPath $installer
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    throw 'The offline WebView2 runtime must have a valid Microsoft signature.'
}
$version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $source 'GenShin_Launcher_Plus.dll')).Version.ToString()
$stamp = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTime]::UtcNow, 'China Standard Time').ToString('yyyyMMdd-HHmmss')
$name = "GLP-$version-test-$stamp-win-x64-selfcontained"
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
$stage = Join-Path $output $name
$null = New-Item -ItemType Directory -Path $stage
Get-ChildItem -LiteralPath $source -Force | Where-Object {
    $_.Name -notin @('Config', 'UserData', 'Logs', 'Staging', 'test-build-diagnostics.json')
} | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $stage -Recurse }
$null = New-Item -ItemType Directory -Path (Join-Path $stage 'Dependencies')
Copy-Item -LiteralPath $installer -Destination (Join-Path $stage 'Dependencies/MicrosoftEdgeWebView2RuntimeInstallerX64.exe')
Copy-Item -LiteralPath (Join-Path $workspace 'LICENSE') -Destination (Join-Path $stage 'LICENSE')
$licenseFolder = Join-Path $stage 'ThirdParty/DotNet'
$null = New-Item -ItemType Directory -Path $licenseFolder -Force
$packageRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$coreVersion = ($frameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' }).version
$desktopVersion = ($frameworks | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' }).version
Copy-Item -LiteralPath (Join-Path $packageRoot "microsoft.netcore.app.runtime.win-x64/$coreVersion/LICENSE.TXT") -Destination (Join-Path $licenseFolder 'LICENSE.NETCORE.txt')
Copy-Item -LiteralPath (Join-Path $packageRoot "microsoft.netcore.app.runtime.win-x64/$coreVersion/THIRD-PARTY-NOTICES.TXT") -Destination (Join-Path $licenseFolder 'THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $packageRoot "microsoft.windowsdesktop.app.runtime.win-x64/$desktopVersion/LICENSE") -Destination (Join-Path $licenseFolder 'LICENSE.DESKTOP.txt')
$utf8 = New-Object System.Text.UTF8Encoding($true)
$readme = @"
原神启动器 Plus · Windows x64 测试版
版本：${version}-test；打包时间：${stamp}（北京时间）

使用：完整解压到独立、可写目录，运行 GenShin_Launcher_Plus.exe。
请勿放在游戏安装目录内。沿用项目原有管理员权限清单，启动时可能出现 UAC 提示。

运行时：已内置 .NET $coreVersion / Windows Desktop Runtime $desktopVersion，
无需另外安装 .NET，也无需安装开发 SDK。
公告和社区登录使用 WebView2；缺少该运行时的机器请先运行：
Dependencies\MicrosoftEdgeWebView2RuntimeInstallerX64.exe
该文件是微软签名的完整离线安装器，未在打包机器上执行安装。
官方下载及运行时说明：https://developer.microsoft.com/en-us/microsoft-edge/webview2/

测试开关：已暂停启动器自身的自动、手动版本检查及必须更新提示。
游戏资源校验、游戏版本检测和下载文件完整性校验继续运行。
上述开关只由 -p:TestBuild=true 编译生效，普通 Release 保留原有行为。

日志：DEBUG 及以上，保存在程序旁 Logs\yyyy-MM-dd.log，最多保留 30 个日志文件。
日志写入前使用现有规则隐藏常见凭据字段，不会自动上传。
请通过日志与反馈页面预览脱敏结果后导出。

配置与档案：包内无用户配置、凭据或抽卡档案；首次运行后在本目录生成。
测试包仅用于本轮反馈，不代表所有游戏安装、账号与社区接口已完成实机验证。
包内 test-build.json 记录构建标记，package-files.json 记录文件 SHA256。
仅在测试版支持 --test-build-diagnostics，可验证运行时、更新开关与日志输出。
"@
[IO.File]::WriteAllText((Join-Path $stage '测试说明.txt'), $readme, $utf8)
$metadata = [ordered]@{
    version = "$version-test"; architecture = 'win-x64'; selfContained = $true
    builtAtChinaTime = $stamp; launcherVersionChecks = 'disabled'; logLevel = 'Debug'
    dotnetRuntime = $coreVersion; desktopRuntime = $desktopVersion
    webview2Installer = 'Dependencies/MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
    webview2Signature = $signature.Status.ToString(); webview2Signer = $signature.SignerCertificate.Subject
}
[IO.File]::WriteAllText((Join-Path $stage 'test-build.json'), ($metadata | ConvertTo-Json -Depth 5), $utf8)
$files = @(Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object {
    [ordered]@{ path = $_.FullName.Substring($stage.Length + 1).Replace('\','/'); bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
[IO.File]::WriteAllText((Join-Path $stage 'package-files.json'), ($files | ConvertTo-Json -Depth 4), $utf8)
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $output ($name + '.zip')
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(($zip + '.sha256'), "$hash  $name.zip`n", (New-Object System.Text.UTF8Encoding($false)))
[pscustomobject]@{package=$zip;bytes=(Get-Item -LiteralPath $zip).Length;sha256=$hash;files=$files.Count;stagingDirectory=$stage} | ConvertTo-Json
