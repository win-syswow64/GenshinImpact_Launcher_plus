param([switch]$Preview)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$output = Join-Path $workspace 'artifacts/verify/bin/'
$appIntermediate = Join-Path $workspace 'artifacts/verify/app-obj/'
$testIntermediate = Join-Path $workspace 'artifacts/verify/test-obj/'

# Separate intermediate directories prevent the test apphost from replacing the launcher apphost.
& dotnet build (Join-Path $workspace 'GenShin_Launcher_Plus/GenShin_Launcher_Plus.csproj') -c Release --no-restore -p:ProduceReferenceAssembly=false "-p:IntermediateOutputPath=$appIntermediate" "-p:OutputPath=$output" -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& dotnet build (Join-Path $workspace 'Tests/GenshinLauncherPlus.SmokeTests/GenshinLauncherPlus.SmokeTests.csproj') -c Release --no-restore -p:BuildProjectReferences=false -p:ProduceReferenceAssembly=false "-p:IntermediateOutputPath=$testIntermediate" "-p:OutputPath=$output" -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& dotnet (Join-Path $output 'GenshinLauncherPlus.SmokeTests.dll')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($Preview) {
    # Render the source XAML to artifacts/ui-redesign/ and refresh the UI/feature
    # hand-off document in docs/ so both always match the catalog and the views.
    & dotnet (Join-Path $output 'GenshinLauncherPlus.SmokeTests.dll') --ui-map $workspace
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & dotnet (Join-Path $output 'GenshinLauncherPlus.SmokeTests.dll') --ui-preview $workspace
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
