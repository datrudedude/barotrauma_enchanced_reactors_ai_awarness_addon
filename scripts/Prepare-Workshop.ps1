[CmdletBinding()]
param(
    [string] $GameDir,
    [string] $EnhancedReactorsDir,
    [string] $LocalModsDir,
    [UInt64] $WorkshopId,
    [string] $LinuxGameDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Get-ModPath.ps1')
. (Join-Path $PSScriptRoot 'WorkshopRelease.ps1')
if (-not $GameDir) {
    $GameDir = Get-ModPath -EnvironmentVariable BAROTRAUMA_DIR -PropertyName BarotraumaDir
}
if (-not $GameDir) { throw 'Set BarotraumaDir in Directory.Build.local.props, set BAROTRAUMA_DIR or pass -GameDir.' }
if (-not $LinuxGameDir) { $LinuxGameDir = $env:BAROTRAUMA_LINUX_DIR }
if (-not $LinuxGameDir) { throw 'Pass -LinuxGameDir or set BAROTRAUMA_LINUX_DIR to the native Linux game installation.' }
if (-not $LocalModsDir) {
    $LocalModsDir = Get-ModPath -EnvironmentVariable LOCAL_MODS_DIR -PropertyName LocalModsDir
}
if (-not $LocalModsDir) {
    $LocalModsDir = Join-Path $GameDir 'LocalMods'
}
$LocalModsDir = (Resolve-Path -LiteralPath $LocalModsDir).ProviderPath

# Test-Mod builds the Release package before running the server scenarios.
$testPath = Join-Path $PSScriptRoot 'Test-Mod.ps1'
& $testPath -GameDir $GameDir -LinuxGameDir $LinuxGameDir -EnhancedReactorsDir $EnhancedReactorsDir

$packageDir = Join-Path $repoRoot 'artifacts\Release\EnhancedReactorAIMod'
$manifest = [xml](Get-Content -LiteralPath (Join-Path $packageDir 'filelist.xml') -Raw -Encoding UTF8)
$versionText = $manifest.DocumentElement.GetAttribute('modversion')
$releaseVersion = [Version] $versionText
if ($releaseVersion.Build -lt 0) { throw 'Use a three- or four-part numeric mod version in mod/filelist.xml.' }
if ($releaseVersion.Revision -lt 0) {
    $releaseVersion = [Version]::new($releaseVersion.Major, $releaseVersion.Minor, $releaseVersion.Build, 0)
}
Assert-AddonAssemblyVersions $packageDir $releaseVersion

& (Join-Path $PSScriptRoot 'Install-ModPackage.ps1') -PackageDir $packageDir -LocalModsDir $LocalModsDir -WorkshopId $WorkshopId -WorkshopRelease
Write-Host "Release $versionText is ready. Open Mods > Publish in Barotrauma to submit it to Steam."
