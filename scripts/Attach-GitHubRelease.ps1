$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'WorkshopRelease.ps1')

if ($env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main') {
    throw 'Attaching an addon archive requires a manual release run from main.'
}

$package = (Resolve-Path -LiteralPath $env:WORKSHOP_PACKAGE).ProviderPath
$hash = Get-WorkshopPackageHash $package -RequireAddonLayout
if ($hash -cne $env:EXPECTED_PACKAGE_HASH) {
    throw 'The release artifact differs from the verified package.'
}

$release = Get-WorkshopGitHubRelease
$name = "EnhancedReactorAIMod-$($release.Version)-Windows-Linux.zip"
$archive = Join-Path $env:RUNNER_TEMP $name
New-AddonReleaseArchive $package $archive
$digest = 'sha256:' + (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()

$release = Get-WorkshopGitHubRelease
if (Test-AddonReleaseAsset $release $name $digest) {
    Write-Host "GitHub Release already contains the verified $name."
    exit 0
}

gh release upload $env:RELEASE_TAG $archive --repo $env:GITHUB_REPOSITORY
if ($LASTEXITCODE -ne 0) { throw "GitHub Release upload failed for $name." }
if (!(Test-AddonReleaseAsset (Get-WorkshopGitHubRelease) $name $digest)) {
    throw "GitHub Release upload could not be confirmed for $name."
}
Write-Host "Verified $name ($digest)."
