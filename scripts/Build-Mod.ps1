[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [switch] $Install,
    [string] $LocalModsDir,
    [string] $GameDir,
    [string] $LinuxGameDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Get-ModPath.ps1')
if (-not $GameDir) {
    $GameDir = Get-ModPath -EnvironmentVariable BAROTRAUMA_DIR -PropertyName BarotraumaDir
}
if (-not $GameDir) { throw 'Set BarotraumaDir in Directory.Build.local.props, set BAROTRAUMA_DIR or pass -GameDir.' }
$builds = [ordered]@{ Windows = (Resolve-Path -LiteralPath $GameDir).ProviderPath }
if ($LinuxGameDir) {
    $builds['Linux'] = (Resolve-Path -LiteralPath $LinuxGameDir).ProviderPath
}

$packageName = 'EnhancedReactorAIMod'
$artifactDir = Join-Path $repoRoot "artifacts/$Configuration"
$packageDir = Join-Path $artifactDir $packageName

if ($Install) {
    if (-not $LocalModsDir) {
        $LocalModsDir = Get-ModPath -EnvironmentVariable LOCAL_MODS_DIR -PropertyName LocalModsDir
    }
    if (-not $LocalModsDir) {
        $LocalModsDir = Join-Path $GameDir 'LocalMods'
    }
    if (-not (Test-Path -LiteralPath $LocalModsDir -PathType Container)) {
        throw "LocalMods directory not found: $LocalModsDir. Pass -LocalModsDir with the correct path."
    }
}

foreach ($build in $builds.GetEnumerator()) {
    dotnet build (Join-Path $repoRoot 'EnhancedReactorAI.sln') --configuration $Configuration "-p:BarotraumaPlatform=$($build.Key)" "-p:BarotraumaDir=$($build.Value)"
    if ($LASTEXITCODE -ne 0) {
        throw "$($build.Key) build failed (exit code $LASTEXITCODE)."
    }
}

# Assemble a fresh package, so removed mod content does not survive a rebuild.
$stagingDir = Join-Path $artifactDir ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
try {
    Get-ChildItem -LiteralPath (Join-Path $repoRoot 'mod') | Where-Object Name -ne 'Logs' |
        Copy-Item -Destination $stagingDir -Recurse
    $pluginInfoPath = Join-Path $stagingDir 'PluginInfo.xml'
    $pluginInfo = [xml](Get-Content -LiteralPath $pluginInfoPath -Raw -Encoding UTF8)
    foreach ($entry in $pluginInfo.SelectNodes('/PluginInfo/MainAssemblyInfo')) {
        if ($entry.platforms -notin $builds.Keys) {
            [void]$entry.ParentNode.RemoveChild($entry)
            continue
        }
        $assembly = "EnhancedReactorAI.$($entry.targets)"
        $outputDir = Join-Path $repoRoot "src/$($entry.targets)/bin/$($entry.platforms)/$Configuration/net8.0"
        $destination = Join-Path $stagingDir "$($entry.platforms)/$($entry.targets)"
        New-Item -ItemType Directory -Path $destination | Out-Null
        Copy-Item -LiteralPath (Join-Path $outputDir "$assembly.dll") -Destination $destination
        if ($Configuration -eq 'Debug') {
            Copy-Item -LiteralPath (Join-Path $outputDir "$assembly.pdb") -Destination $destination
        }
    }
    if ($builds.Count -eq 1) { $pluginInfo.Save($pluginInfoPath) }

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
