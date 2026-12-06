[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [switch] $Install,
    [string] $LocalModsDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$packageName = 'EnhancedReactorAIMod'
$artifactDir = Join-Path $repoRoot "artifacts\$Configuration"
$packageDir = Join-Path $artifactDir $packageName

if ($Install) {
    . (Join-Path $PSScriptRoot 'Get-ModPath.ps1')
    if (-not $LocalModsDir) {
        $LocalModsDir = Get-ModPath -EnvironmentVariable LOCAL_MODS_DIR -PropertyName LocalModsDir
    }
    if (-not $LocalModsDir) {
        $gameDir = Get-ModPath -EnvironmentVariable BAROTRAUMA_DIR -PropertyName BarotraumaDir
        if (-not $gameDir) { throw 'Set BarotraumaDir in Directory.Build.local.props or set BAROTRAUMA_DIR.' }
        $LocalModsDir = Join-Path $gameDir 'LocalMods'
    }
    if (-not (Test-Path -LiteralPath $LocalModsDir -PathType Container)) {
        throw "LocalMods directory not found: $LocalModsDir. Pass -LocalModsDir with the correct path."
    }
}

dotnet build (Join-Path $repoRoot 'EnhancedReactorAI.sln') --configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed (exit code $LASTEXITCODE)."
}

# Assemble a fresh package, so removed mod content does not survive a rebuild.
$stagingDir = Join-Path $artifactDir ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
try {
    Copy-Item -Path (Join-Path $repoRoot 'mod\*') -Destination $stagingDir -Recurse
    foreach ($target in 'Client', 'Server') {
        $assembly = "EnhancedReactorAI.$target"
        $outputDir = Join-Path $repoRoot "src\$target\bin\$Configuration\net8.0"
        $destination = Join-Path $stagingDir "Windows\$target"
        New-Item -ItemType Directory -Path $destination | Out-Null
        Copy-Item -LiteralPath (Join-Path $outputDir "$assembly.dll") -Destination $destination
        if ($Configuration -eq 'Debug') {
            Copy-Item -LiteralPath (Join-Path $outputDir "$assembly.pdb") -Destination $destination
        }
    }

    if (Test-Path -LiteralPath $packageDir) {
        $resolvedArtifactDir = (Resolve-Path -LiteralPath $artifactDir).ProviderPath
        $existingPackage = Get-Item -LiteralPath $packageDir -Force
        $expectedPackage = Join-Path $resolvedArtifactDir $packageName
        if ($existingPackage.FullName -ne $expectedPackage -or
            ($existingPackage.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected package path: $($existingPackage.FullName)"
        }
        Remove-Item -LiteralPath $existingPackage.FullName -Recurse -Force
    }
    Rename-Item -LiteralPath $stagingDir -NewName $packageName
}
finally {
    if (Test-Path -LiteralPath $stagingDir -PathType Container) {
        $stagingItem = Get-Item -LiteralPath $stagingDir -Force
        $resolvedArtifactDir = (Resolve-Path -LiteralPath $artifactDir).ProviderPath
        if ($stagingItem.Parent.FullName -eq $resolvedArtifactDir -and
            -not ($stagingItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $stagingItem.FullName -Recurse -Force
        }
    }
}
Write-Host "Package: $packageDir"

if ($Install) {
    & (Join-Path $PSScriptRoot 'Install-ModPackage.ps1') -PackageDir $packageDir -LocalModsDir $LocalModsDir
}
