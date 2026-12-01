[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$GameDirectory,
    [Parameter(Mandatory)]
    [string]$LauncherDll
)

$ErrorActionPreference = 'Stop'
$game = Get-Item -LiteralPath $GameDirectory
$launcher = Get-Item -LiteralPath $LauncherDll
if (-not $game.PSIsContainer -or $launcher.PSIsContainer -or $launcher.Extension -ne '.dll') {
    throw 'Provide the game installation directory and the built GenShin_Launcher_Plus.dll.'
}

& dotnet $launcher.FullName --migrate-sophon-cache $game.FullName
exit $LASTEXITCODE
