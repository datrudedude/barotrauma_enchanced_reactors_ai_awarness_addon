[CmdletBinding()]
param(
    [string] $GameDir,
    [string] $EnhancedReactorsDir,
    [string] $LocalModsDir,
    [UInt64] $WorkshopId
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Get-ModPath.ps1')
if (-not $GameDir) {
    $GameDir = Get-ModPath -EnvironmentVariable BAROTRAUMA_DIR -PropertyName BarotraumaDir
}
if (-not $GameDir) { throw 'Set BarotraumaDir in Directory.Build.local.props, set BAROTRAUMA_DIR or pass -GameDir.' }
if (-not $LocalModsDir) {
    $LocalModsDir = Get-ModPath -EnvironmentVariable LOCAL_MODS_DIR -PropertyName LocalModsDir
}
if (-not $LocalModsDir) {
    $LocalModsDir = Join-Path $GameDir 'LocalMods'
}
$LocalModsDir = (Resolve-Path -LiteralPath $LocalModsDir).ProviderPath

# Test-Mod builds the Release package before running the server scenarios.
$testPath = Join-Path $PSScriptRoot 'Test-Mod.ps1'
$testArguments = @('-GameDir', $GameDir)
if ($EnhancedReactorsDir) { $testArguments += @('-EnhancedReactorsDir', $EnhancedReactorsDir) }
powershell -NoProfile -ExecutionPolicy Bypass -File $testPath @testArguments
if ($LASTEXITCODE -ne 0) {
    throw 'The release failed its scenario tests. LocalMods was not updated.'
}

$packageDir = Join-Path $repoRoot 'artifacts\Release\EnhancedReactorAIMod'
$manifest = [xml](Get-Content -LiteralPath (Join-Path $packageDir 'filelist.xml') -Raw -Encoding UTF8)
$versionText = $manifest.DocumentElement.GetAttribute('modversion')
$releaseVersion = [Version] $versionText
if ($releaseVersion.Build -lt 0) { throw 'Use a three- or four-part numeric mod version in mod/filelist.xml.' }
if ($releaseVersion.Revision -lt 0) {
    $releaseVersion = [Version]::new($releaseVersion.Major, $releaseVersion.Minor, $releaseVersion.Build, 0)
}
foreach ($target in 'Client', 'Server') {
    $dll = Join-Path $packageDir "Windows\$target\EnhancedReactorAI.$target.dll"
    $compiledVersion = [Reflection.AssemblyName]::GetAssemblyName($dll).Version
    if ($compiledVersion -ne $releaseVersion) {
        throw "$target assembly version is $compiledVersion. Match the version in src/Directory.Build.targets to mod/filelist.xml."
    }
}

& (Join-Path $PSScriptRoot 'Install-ModPackage.ps1') -PackageDir $packageDir -LocalModsDir $LocalModsDir -WorkshopId $WorkshopId -WorkshopRelease
Write-Host "Release $versionText is ready. Open Mods > Publish in Barotrauma to submit it to Steam."
