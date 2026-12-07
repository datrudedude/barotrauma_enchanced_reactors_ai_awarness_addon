[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Resolve', 'Inspect', 'Publish')]
    [string] $Phase
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SteamCmd.ps1')
. (Join-Path $PSScriptRoot 'WorkshopRelease.ps1')

if ($Phase -eq 'Publish' -and
    ($env:PUBLISH -ne 'true' -or $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main')) {
    throw 'Workshop publication requires a manual publish run from main.'
}

[UInt64] $itemId = 0
if (!$env:RELEASE_TAG -and ($env:PUBLISH -eq 'true' -or $env:ATTACH_RELEASE_ASSET -eq 'true')) {
    throw 'Select a GitHub Release tag when enabling either upload.'
}
if ($env:RELEASE_TAG) {
    if ($env:WORKSHOP_ID -notmatch '^[1-9][0-9]*$' -or
        ![UInt64]::TryParse($env:WORKSHOP_ID, [ref] $itemId) -or $itemId -eq 3045796581) {
        throw 'Set STEAM_WORKSHOP_ID to the existing addon Workshop item.'
    }
}
$githubOnly = $env:ATTACH_RELEASE_ASSET -eq 'true' -and $env:PUBLISH -ne 'true'

if ($Phase -eq 'Resolve') {
    if ($env:RELEASE_TAG) {
        $release = Get-WorkshopGitHubRelease
        if (!$githubOnly) { $null = Get-WorkshopChangeNote $release.Notes $release.Version }
        $manifest = Get-WorkshopManifest (Join-Path $repoRoot 'mod')
        if ((Get-ReleaseVersion $manifest.DocumentElement.GetAttribute('modversion')) -ne $release.Version) {
            throw 'The mod manifest version differs from the release tag.'
        }
        Write-Host "Validated GitHub Release $env:RELEASE_TAG."
    }
    exit 0
}

$package = (Resolve-Path -LiteralPath $env:WORKSHOP_PACKAGE).ProviderPath
$hash = Get-WorkshopPackageHash $package -RequireAddonLayout
if (!$env:RELEASE_TAG -and $Phase -eq 'Inspect') {
    Write-Host "Verified the addon package. SHA-256: $hash"
    exit 0
}

$release = Get-WorkshopGitHubRelease
$manifest = Get-WorkshopManifest $package
Assert-WorkshopPackageVersion $manifest $package $itemId $release.Version
$readOnlySteam = Join-Path $env:RUNNER_TEMP 'steamcmd-workshop-readonly'
$steamConfigVdf = $env:STEAM_CONFIG_VDF
$env:STEAM_CONFIG_VDF = $null

if ($Phase -eq 'Inspect') {
    $fingerprint = Get-WorkshopSourceFingerprint $env:GITHUB_SHA
    $comment = $manifest.CreateComment(" workshop-content-sha256:v1:$fingerprint ")
    [void]$manifest.DocumentElement.AppendChild($comment)
    $manifest.Save((Join-Path $package 'filelist.xml'))
    $hash = Get-WorkshopPackageHash $package -RequireAddonLayout

    if ($githubOnly) {
        "package_hash=$hash" >> $env:GITHUB_OUTPUT
        Write-Host "Verified the GitHub Release package. SHA-256: $hash"
        exit 0
    }

    $revision = Get-SteamWorkshopRevision $itemId
    $published = Get-PublishedWorkshopPackage $readOnlySteam $itemId $revision
    Assert-NewWorkshopPackage $release.Version $hash $published
    $versionOnly = $fingerprint -ceq $published.Fingerprint
    if ($versionOnly) {
        Write-Warning 'The addon files and build inputs match the published release apart from the version. Publication requires approval.'
        if ($env:PUBLISH -eq 'true') {
            $environment = Get-ReleaseGitHubJson 'environments/workshop-version-only'
            $review = $environment.protection_rules | Where-Object type -eq 'required_reviewers'
            if (!$review.reviewers) { throw 'Configure required reviewers on the workshop-version-only environment.' }
        }
    } elseif (!$published.Fingerprint) {
        Write-Warning 'The published package has no known source fingerprint. The version and package hash were checked.'
    }
    "package_hash=$hash" >> $env:GITHUB_OUTPUT
    "workshop_revision=$revision" >> $env:GITHUB_OUTPUT
    "version_only=$($versionOnly.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
    Write-Host "Workshop version $($published.Version) checked. Candidate $($release.Version) SHA-256: $hash"
    exit 0
}

if ($hash -cne $env:EXPECTED_PACKAGE_HASH -or !$env:EXPECTED_WORKSHOP_REVISION) {
    throw 'The release artifact differs from the verified package, or has no verified Workshop baseline.'
}

$revision = Get-SteamWorkshopRevision $itemId
if ($revision -cne $env:EXPECTED_WORKSHOP_REVISION) {
    throw 'The published Workshop package changed after the release was checked.'
}
$published = Get-PublishedWorkshopPackage $readOnlySteam $itemId $revision
Assert-NewWorkshopPackage $release.Version $hash $published
$fingerprint = Get-WorkshopSourceFingerprint $env:GITHUB_SHA
Assert-WorkshopApproval $fingerprint $published $env:VERSION_ONLY_APPROVAL

$steamDirectory = Join-Path $env:RUNNER_TEMP 'steamcmd-workshop-upload'
Initialize-SteamCmd $steamDirectory
$steam = Join-Path $steamDirectory 'steamcmd.exe'
Push-Location -LiteralPath $steamDirectory
try {
    & $steam '+quit' | Write-Host
    if ($LASTEXITCODE -notin 0, 7) { throw 'Could not initialize SteamCMD for upload.' }
} finally {
    Pop-Location
}
$env:STEAM_CONFIG_VDF = $steamConfigVdf
Set-SteamCmdLogin $steamDirectory
$steamConfigVdf = $null

$release = Get-WorkshopGitHubRelease
$note = Get-WorkshopChangeNote $release.Notes $release.Version
$contentFolder = ConvertTo-WorkshopVdfValue ($package.Replace('\', '/'))
$config = Join-Path $env:RUNNER_TEMP 'workshop.vdf'
$vdf = @"
"workshopitem"
{
    "appid" "602960"
    "publishedfileid" "$itemId"
    "contentfolder" "$contentFolder"
    "changenote" "$note"
}
"@
[IO.File]::WriteAllText($config, $vdf, [Text.UTF8Encoding]::new($false))

Assert-WorkshopMainTip
if ((Get-SteamWorkshopRevision $itemId) -cne $revision) {
    throw 'The published Workshop package changed before upload.'
}

Push-Location -LiteralPath $steamDirectory
try {
    try {
        $output = & $steam '+@ShutdownOnFailedCommand' 1 '+@NoPromptForPassword' 1 '+login' $env:STEAM_USERNAME '+workshop_build_item' $config '+quit'
        $exitCode = $LASTEXITCODE
        $output | Write-Host
        if ($exitCode -ne 0 -or ($output -match 'ERROR!') -or !($output -match 'Success[.!]')) {
            Write-Warning "SteamCMD did not confirm the upload (exit code $exitCode). Checking the published package."
        }
    } catch {
        Write-Warning 'SteamCMD stopped before confirming the upload. Checking the published package.'
    }
} finally {
    Pop-Location
}

$confirmedRevision = Wait-WorkshopPackage $readOnlySteam $itemId $revision $release.Version $hash
Write-Host "Verified Workshop version $($release.Version), content revision $confirmedRevision."
exit 0
