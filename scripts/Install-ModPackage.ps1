[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageDir,
    [Parameter(Mandatory)]
    [string] $LocalModsDir,
    [UInt64] $WorkshopId,
    [switch] $WorkshopRelease
)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDir).ProviderPath
$installDir = Join-Path (Resolve-Path -LiteralPath $LocalModsDir).ProviderPath 'EnhancedReactorAIMod'
$manifestPath = Join-Path $installDir 'filelist.xml'
$manifest = [xml](Get-Content -LiteralPath (Join-Path $package 'filelist.xml') -Raw -Encoding UTF8)
$root = $manifest.DocumentElement

if (Test-Path -LiteralPath $installDir) {
    $existing = Get-Item -LiteralPath $installDir -Force
    if (-not $existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "The installed mod path is not a regular directory: $installDir"
    }
}

if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    $previous = [xml](Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8)
    $previousRoot = $previous.DocumentElement
    $previousId = $previousRoot.GetAttribute('steamworkshopid')
    if ($previousRoot.GetAttribute('name') -ne $root.GetAttribute('name') -and
        -not $previousRoot.SelectSingleNode('Dependency[@identifier="enhancedreactors" and @ids="3045796581"]')) {
        throw "The existing package does not match $($root.GetAttribute('name')): $manifestPath"
    }
    if ($previousId -and $previousId -ne '0') {
        [UInt64] $previousNumber = 0
        if (-not [UInt64]::TryParse($previousId, [ref] $previousNumber) -or $previousNumber -eq 0) {
            throw "The installed package contains an invalid Workshop ID: $previousId"
        }
        if ($WorkshopId -ne 0 -and $WorkshopId -ne $previousNumber) {
            throw "The supplied Workshop ID differs from the linked item: $previousNumber"
        }
        $WorkshopId = $previousNumber
    }
}

if ($WorkshopId -ne 0) {
    if ($WorkshopId -eq 3045796581) { throw 'That Workshop ID belongs to the Enhanced Reactors dependency.' }
    $root.SetAttribute('steamworkshopid', $WorkshopId.ToString([Globalization.CultureInfo]::InvariantCulture))
}

$packageFiles = @(Get-ChildItem -LiteralPath $package -File -Recurse)
if ($WorkshopRelease -and (Test-Path -LiteralPath $installDir -PathType Container)) {
    $allowed = @($packageFiles | ForEach-Object { $_.FullName.Substring($package.Length + 1) })
    $previewFiles = 'preview.png', 'preview.jpg', 'preview.jpeg'
    $generatedSymbols = foreach ($platform in 'Windows', 'Linux') {
        foreach ($target in 'Client', 'Server') { "$platform\$target\EnhancedReactorAI.$target.pdb" }
    }
    $installedFiles = @(Get-ChildItem -LiteralPath $installDir -File -Recurse -Force)
    $extra = @($installedFiles | ForEach-Object { $_.FullName.Substring($installDir.Length + 1) } |
        Where-Object { $_ -notin $allowed -and $_ -notin $previewFiles -and $_ -notin $generatedSymbols })
    if ($extra.Count -gt 0) {
        throw "The Workshop folder contains files outside the release package: $($extra -join ', ')"
    }
    foreach ($relative in $generatedSymbols) {
        $symbolPath = Join-Path $installDir $relative
        if ($relative -notin $allowed -and (Test-Path -LiteralPath $symbolPath -PathType Leaf)) {
            Remove-Item -LiteralPath $symbolPath
        }
    }
}

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
foreach ($file in $packageFiles) {
    $relative = $file.FullName.Substring($package.Length + 1)
    if ($relative -eq 'filelist.xml') { continue }
    $destination = Join-Path $installDir $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
}
$manifest.Save($manifestPath)
Write-Host "Installed: $installDir"
if ($WorkshopId -ne 0) {
    Write-Host "Linked Workshop item: https://steamcommunity.com/sharedfiles/filedetails/?id=$WorkshopId"
}
