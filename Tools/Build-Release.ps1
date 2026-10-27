param(
    [string[]] $Rid = @('win-x64', 'win-x86', 'win-arm64'),
    [switch] $SelfContained,
    [switch] $SkipUnverified
)

# Builds every promised release target. Only win-x64 is verified in this repository:
# the other targets are produced for inspection and are not counted as supported until
# they are actually started on that platform.
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$project = Join-Path $workspace 'GenShin_Launcher_Plus/GenShin_Launcher_Plus.csproj'
$outputRoot = Join-Path $workspace 'artifacts/release'
$verified = @('win-x64')

$failed = @()
foreach ($target in $Rid) {
    $isVerified = $verified -contains $target
    if ($SkipUnverified -and -not $isVerified) {
        Write-Host "跳过未验证目标 $target"
        continue
    }

    $out = Join-Path $outputRoot $target
    $selfContained = if ($SelfContained) { 'true' } else { 'false' }
    Write-Host "==> 构建 $target（已验证：$isVerified）"
    & dotnet publish $project -c Release -r $target --self-contained $selfContained `
        "-p:IntermediateOutputPath=$outputRoot/$target-obj/" "-p:OutputPath=$out/" -v minimal
    if ($LASTEXITCODE -ne 0) {
        $failed += $target
        Write-Warning "$target 构建失败"
        continue
    }

    # Native dependencies and their licenses must travel with the package.
    $required = @(
        'runtimes/win-x64/native/Snap.HPatch.dll',
        'ThirdParty/SnapHPatch/LICENSE'
    )
    foreach ($relative in $required) {
        $path = Join-Path $out $relative
        if (-not (Test-Path $path)) { Write-Warning "$target 缺少 $relative" }
    }
    Write-Host "$target 输出：$out"
}

if ($failed.Count -gt 0) {
    Write-Error "以下目标构建失败：$($failed -join ', ')"
    exit 1
}
Write-Host '构建完成。未验证目标仅用于检查，不作为已支持平台。'
