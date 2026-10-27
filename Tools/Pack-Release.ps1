param(
    [Parameter(Mandatory = $true)][string] $SourceDirectory,
    [Parameter(Mandatory = $true)][string] $Version,
    [string] $OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/feed'),
    [ValidateSet('Portable', 'Setup')][string] $InstallType = 'Portable',
    [string] $Architecture = 'x64',
    [string] $UrlPrefix = '',
    [string] $Title = '',
    [string] $Notes = '',
    [switch] $Required
)

# Produces this launcher's own release feed: content addressed blobs, a file level
# manifest and a package. Application identity and release source stay with this
# project; nothing here packages another application.
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path $SourceDirectory).Path
$output = New-Object System.IO.DirectoryInfo $OutputDirectory
if (-not $output.Exists) { $null = $output.Create() }

$executable = Join-Path $source 'GenshinLauncherPlus.exe'
if (-not (Test-Path $executable)) { throw "源目录缺少主程序 GenshinLauncherPlus.exe：$source" }
if ([string]::IsNullOrWhiteSpace($UrlPrefix)) {
    $UrlPrefix = "https://example.invalid/glp/$Version/blobs"
    Write-Warning "未提供 -UrlPrefix，清单中写入占位地址 $UrlPrefix；发布前请替换为真实地址。"
}

$skipPrefixes = @('Config\', 'UserData\', 'Logs\', 'Staging\')
$blobRoot = Join-Path $output.FullName 'blobs'
if (-not (Test-Path $blobRoot)) { $null = (New-Object System.IO.DirectoryInfo $blobRoot).Create() }

$files = New-Object System.Collections.Generic.List[object]
$totalBytes = 0L
foreach ($item in Get-ChildItem -Path $source -Recurse -File) {
    $relative = $item.FullName.Substring($source.Length).TrimStart('\')
    if ($skipPrefixes | Where-Object { $relative.StartsWith($_, [System.StringComparison]::OrdinalIgnoreCase) }) { continue }

    $hash = (Get-FileHash -Path $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $blob = Join-Path $blobRoot $hash
    if (-not (Test-Path $blob)) { Copy-Item -Path $item.FullName -Destination $blob }
    $totalBytes += $item.Length
    $files.Add([ordered]@{
        id   = $hash
        path = $relative.Replace('\', '/')
        size = [int64] $item.Length
        hash = $hash
    })
}
if ($files.Count -eq 0) { throw '源目录没有可发布的文件。' }

$manifest = [ordered]@{
    version       = $Version
    architecture  = $Architecture
    install_type  = $InstallType
    file_count    = $files.Count
    size          = [int64] $totalBytes
    url_prefix    = $UrlPrefix.TrimEnd('/')
    url_suffix    = $null
    files         = $files
    delete_files  = @()
}
$manifestPath = Join-Path $output.FullName 'manifest.json'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8

# Portable/setup package: the same payload as one archive, with its own hash.
$packageName = "GLP-$Version-$Architecture-$InstallType.zip"
$packagePath = Join-Path $output.FullName $packageName
if (Test-Path $packagePath) { Remove-Item $packagePath -Force }
Compress-Archive -Path (Join-Path $source '*') -DestinationPath $packagePath -CompressionLevel Optimal
$packageHash = (Get-FileHash -Path $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
$packageSize = (Get-Item $packagePath).Length

$releaseInfo = [ordered]@{
    version  = $Version
    releases = [ordered]@{
        "$Architecture-$InstallType".ToLower() = [ordered]@{
            version             = $Version
            architecture        = $Architecture
            install_type        = $InstallType
            build_time          = (Get-Date).ToString('o')
            disable_auto_update = $false
            required            = [bool] $Required
            title               = $Title
            notes               = $Notes
            manifest_url        = "$($UrlPrefix.TrimEnd('/'))/../manifest.json"
            package_url         = "$($UrlPrefix.TrimEnd('/'))/../$packageName"
            package_size        = [int64] $packageSize
            package_hash        = $packageHash
            setup               = [ordered]@{
                url       = "$($UrlPrefix.TrimEnd('/'))/../$packageName"
                file_name = $packageName
                size      = [int64] $packageSize
                hash      = $packageHash
            }
        }
    }
}
$releasePath = Join-Path $output.FullName 'release.json'
$releaseInfo | ConvertTo-Json -Depth 8 | Set-Content -Path $releasePath -Encoding UTF8

Write-Host "清单：$manifestPath（$($files.Count) 个文件，$totalBytes 字节）"
Write-Host "安装包：$packagePath（$packageSize 字节，sha256=$packageHash）"
Write-Host "发布信息：$releasePath"
Write-Host '注意：包内不包含 Config、UserData 与 Logs；启动器更新时也不会覆盖这些目录。'
