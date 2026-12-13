$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $projectRoot 'scripts/WorkshopRelease.ps1')

function Assert-Equal($Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "Expected '$Expected', got '$Actual'." }
}

function Assert-Rejected([scriptblock] $Check, [string] $Message) {
    try { & $Check | Out-Null } catch {
        if ($_.Exception.Message -like $Message) { return }
        throw
    }
    throw "Expected an error matching '$Message'."
}

foreach ($tag in '0.4.0', 'v0.4.0', 'release-0.4.0', 'release_0.4.0', 'Release0.4.0') {
    Assert-Equal (Get-ReleaseVersion $tag -Tag) ([Version]'0.4.0')
}
foreach ($tag in '0.4', '0.4.0.0', 'v0.4.0-rc', 'release/0.4.0', 'v00.4.0', "v0.4.0`n") {
    Assert-Rejected { Get-ReleaseVersion $tag -Tag } 'Expected a three-part version*'
}
Assert-Rejected { Get-ReleaseVersion 'v0.4.0' } 'Expected a three-part version*'
$published = [pscustomobject]@{ Version = [Version]'0.3.10'; Hash = 'old'; Fingerprint = 'source' }
Assert-Rejected { Assert-NewWorkshopPackage ([Version]'0.3.9') 'new' $published } '*must be newer*'
Assert-Rejected { Assert-NewWorkshopPackage ([Version]'0.3.10') 'new' $published } '*must be newer*'
Assert-Rejected { Assert-NewWorkshopPackage ([Version]'0.3.11') 'old' $published } '*identical*'
Assert-NewWorkshopPackage ([Version]'0.3.11') 'new' $published
Assert-Rejected { Assert-WorkshopApproval 'source' $published 'skipped' } '*requires approval*'
Assert-WorkshopApproval 'source' $published 'success'
Assert-WorkshopApproval 'different' $published 'skipped'
Assert-Equal (Get-WorkshopChangeNote '' ([Version]'0.4.0')) 'Version 0.4.0'
$unicode = [string][char]0x0416
$notes = "English: `"quoted`"`r`n${unicode}: back\slash"
Assert-Equal (Get-WorkshopChangeNote $notes ([Version]'0.4.0')) ('English: \"quoted\"' + "`n${unicode}: back\\slash")
Assert-Rejected { ConvertTo-WorkshopVdfValue "a`0b" } '*unsupported control character*'
Assert-Rejected { Get-WorkshopChangeNote "## a`0b" ([Version]'0.5.0') } '*unsupported control character*'
Assert-Equal (Get-WorkshopChangeNote '---' ([Version]'0.5.0')) 'Version 0.5.0'

# Excerpts from the v0.5.0 GitHub release.
$releaseNotes = @'
## DECONSOL USAGE

- Contaminated NPCs can now find and use decontamination showers on their own.
- NPCs can use sprayers loaded with Deconsol to decontaminate other friendly NPCs.

## OTHER CHANGES

- Added native Linux support.
- Updated compatibility with Barotrauma 1.15.38.1.
'@
$expectedNote = $releaseNotes.Replace('## ', '').Replace("`r`n", "`n")
Assert-Equal (Get-WorkshopChangeNote $releaseNotes ([Version]'0.5.0')) $expectedNote
Assert-Equal (ConvertTo-WorkshopPlainText $expectedNote) $expectedNote
Assert-Equal (ConvertTo-WorkshopPlainText '**Bold** *Italic* ~~Deleted~~ `Deconsol`') 'Bold Italic Deleted Deconsol'
Assert-Equal (ConvertTo-WorkshopPlainText '[**Details**](https://example.org/a_b)') 'Details (https://example.org/a_b)'
Assert-Equal (ConvertTo-WorkshopPlainText '<https://example.org>') 'https://example.org'
Assert-Equal (ConvertTo-WorkshopPlainText "> Important`n`n---`n`n`n`nNext") "Important`n`nNext"
Assert-Equal (ConvertTo-WorkshopPlainText "1. First`n   * Nested`n2. Second") "1. First`n   - Nested`n2. Second"
Assert-Equal (ConvertTo-WorkshopPlainText "- First`n`n  More`n`n- Next") "- First`n`n  More`n`n- Next"
Assert-Equal (ConvertTo-WorkshopPlainText "<!-- Draft -->`n`nVisible") 'Visible'
Assert-Equal (ConvertTo-WorkshopPlainText "~~~text`n## code`n`n  **literal**`n~~~") "## code`n`n  **literal**"
Assert-Equal (ConvertTo-WorkshopPlainText 'Fix #21 in NPC_AI (2 * 3)') 'Fix #21 in NPC_AI (2 * 3)'
Assert-Equal (Get-WorkshopChangeNote "## **$unicode**`n`n$notes" ([Version]'0.5.0')) ("${unicode}`n`n" + 'English: \"quoted\"' + "`n${unicode}: back\\slash")

$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "workshop-release-test-$([Guid]::NewGuid().ToString('N'))")
$repoRoot = $fixture.FullName
function Invoke-FixtureGit {
    $result = git -C $repoRoot @args
    if ($LASTEXITCODE -ne 0) { throw "Could not prepare the Git release fixture (exit code $LASTEXITCODE)." }
    $result
}

try {
    Invoke-FixtureGit init -q
    Invoke-FixtureGit config user.name 'Release Test'
    Invoke-FixtureGit config user.email 'release-test@example.invalid'
    Invoke-FixtureGit remote add origin $repoRoot
    foreach ($directory in 'mod', 'src') { New-Item -ItemType Directory -Path (Join-Path $repoRoot $directory) | Out-Null }
    $manifest = Join-Path $repoRoot 'mod/filelist.xml'
    $targets = Join-Path $repoRoot 'src/Directory.Build.targets'
    $content = Join-Path $repoRoot 'mod/content.xml'
    '<ContentPackage modversion="0.3.10" gameversion="1.2.3" />' | Set-Content -LiteralPath $manifest -Encoding UTF8
    '<Project><PropertyGroup><Version>0.3.10</Version></PropertyGroup></Project>' | Set-Content -LiteralPath $targets -Encoding UTF8
    '<Text>Original</Text>' | Set-Content -LiteralPath $content -Encoding UTF8
    Invoke-FixtureGit add mod src
    Invoke-FixtureGit commit -qm 'Initial fixture'
    $original = Get-WorkshopSourceFingerprint HEAD
    Invoke-FixtureGit tag v0.3.10
    '<ContentPackage modversion="0.3.11" gameversion="1.2.3" />' | Set-Content -LiteralPath $manifest -Encoding UTF8
    '<Project><PropertyGroup><Version>0.3.11</Version></PropertyGroup></Project>' | Set-Content -LiteralPath $targets -Encoding UTF8
    Invoke-FixtureGit commit -qam 'Bump version only'
    Assert-Equal (Get-WorkshopSourceFingerprint HEAD) $original
    Invoke-FixtureGit tag v0.3.11
    Invoke-FixtureGit tag release-0.3.11 -am 'Annotated release tag'
    $env:GITHUB_SHA = Invoke-FixtureGit rev-parse HEAD
    $env:RELEASE_TAG = 'v0.3.11'
    function Get-ReleaseGitHubJson([string] $Path) {
        if ($Path -ne "releases/tags/$env:RELEASE_TAG") { throw 'Unexpected GitHub API request.' }
        if ($script:releaseMissing) { throw 'Release was not found.' }
        [pscustomobject]@{ tag_name = $env:RELEASE_TAG; body = ''; published_at = '2026-01-01'; draft = $false; prerelease = $script:prerelease }
    }
    Assert-Equal (Get-WorkshopGitHubRelease).Version ([Version]'0.3.11')
    $env:RELEASE_TAG = 'release-0.3.11'
    Assert-Equal (Get-WorkshopGitHubRelease).Version ([Version]'0.3.11')
    $script:prerelease = $true
    Assert-Rejected { Get-WorkshopGitHubRelease } 'Select a published stable GitHub Release.'
    $script:prerelease = $false
    $script:releaseMissing = $true
    Assert-Rejected { Get-WorkshopGitHubRelease } 'Release was not found.'
    $script:releaseMissing = $false
    $env:RELEASE_TAG = 'v0.3.10'
    Assert-Rejected { Get-WorkshopGitHubRelease } '*must point to the commit being built*'
    $before = Get-WorkshopPackageHash (Join-Path $repoRoot 'mod')
    '<Text>Edited</Text>' | Set-Content -LiteralPath $content -Encoding UTF8
    Invoke-FixtureGit commit -qam 'Change mod content'
    if ((Get-WorkshopSourceFingerprint HEAD) -ceq $original -or (Get-WorkshopPackageHash (Join-Path $repoRoot 'mod')) -ceq $before) {
        throw 'Editing a packaged file must change the fingerprints.'
    }
    Assert-Rejected { Get-WorkshopPackageHash (Join-Path $repoRoot 'mod') -RequireAddonLayout } '*missing required files*'

    $package = Join-Path $repoRoot 'package'
    Copy-Item -LiteralPath (Join-Path $projectRoot 'mod') -Destination $package -Recurse
    foreach ($platform in 'Windows', 'Linux') {
        foreach ($target in 'Client', 'Server') {
            $folder = Join-Path $package "$platform/$target"
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
            'Fixture bytes' | Set-Content -LiteralPath (Join-Path $folder "EnhancedReactorAI.$target.dll")
        }
    }
    $packageHash = Get-WorkshopPackageHash $package -RequireAddonLayout
    $archiveName = 'EnhancedReactorAIMod-0.3.11-Windows-Linux.zip'
    $archive = Join-Path $repoRoot $archiveName
    New-AddonReleaseArchive $package $archive
    $extracted = Join-Path $repoRoot 'extracted'
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)
    Assert-Equal (Get-WorkshopPackageHash (Join-Path $extracted 'EnhancedReactorAIMod') -RequireAddonLayout) $packageHash

    foreach ($file in Get-ChildItem -LiteralPath $package -File -Recurse) {
        $file.LastWriteTimeUtc = [datetime]::UtcNow.AddDays(-1)
    }
    $rebuilt = Join-Path $repoRoot 'rebuilt.zip'
    New-AddonReleaseArchive $package $rebuilt
    $archiveHash = (Get-FileHash -LiteralPath $archive).Hash
    Assert-Equal (Get-FileHash -LiteralPath $rebuilt).Hash $archiveHash
    $digest = 'sha256:' + $archiveHash.ToLowerInvariant()
    $githubRelease = [pscustomobject]@{ Assets = @() }
    Assert-Equal (Test-AddonReleaseAsset $githubRelease $archiveName $digest) $false
    $githubRelease.Assets = @([pscustomobject]@{ name = $archiveName; state = 'uploaded'; digest = $digest })
    Assert-Equal (Test-AddonReleaseAsset $githubRelease $archiveName $digest) $true
    Assert-Rejected { Test-AddonReleaseAsset $githubRelease $archiveName 'sha256:other' } '*will not be overwritten*'
    $githubRelease.Assets[0].state = 'starter'
    Assert-Rejected { Test-AddonReleaseAsset $githubRelease $archiveName $digest } '*will not be overwritten*'

    $pluginInfoPath = Join-Path $package 'PluginInfo.xml'
    $pluginInfo = [xml](Get-Content -LiteralPath $pluginInfoPath -Raw)
    $linuxClient = $pluginInfo.SelectSingleNode('/PluginInfo/MainAssemblyInfo[@platforms="Linux" and @targets="Client"]')
    [void]$linuxClient.ParentNode.RemoveChild($linuxClient)
    $pluginInfo.Save($pluginInfoPath)
    Assert-Rejected { Get-WorkshopPackageHash $package -RequireAddonLayout } 'PluginInfo.xml must register*'
    Remove-Item -LiteralPath (Join-Path $package 'Linux/Client/EnhancedReactorAI.Client.dll')
    Assert-Rejected { Get-WorkshopPackageHash $package -RequireAddonLayout } '*missing required files*'
} finally {
    $temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\', '/')
    if ($fixture.Parent.FullName.TrimEnd('\', '/') -eq $temp -and $fixture.Name -like 'workshop-release-test-*' -and
        !($fixture.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}

function Get-SteamWorkshopRevision { $script:observedRevision }
function Get-PublishedWorkshopPackage { $script:observedPackage }
$script:observedRevision = '100'
Assert-Rejected { Wait-WorkshopPackage 'mock' 3850605209 '100' ([Version]'0.4.0') 'new' -Attempts 1 } '*could not be confirmed*'
$script:observedRevision = '101'
$script:observedPackage = [pscustomobject]@{ Version = [Version]'0.4.0'; Hash = 'new' }
Assert-Equal (Wait-WorkshopPackage 'mock' 3850605209 '100' ([Version]'0.4.0') 'new' -Attempts 1) '101'
$script:observedPackage.Hash = 'other'
Assert-Rejected { Wait-WorkshopPackage 'mock' 3850605209 '100' ([Version]'0.4.0') 'new' -Attempts 1 } '*could not be confirmed*'
Write-Host 'Workshop release checks passed.'
