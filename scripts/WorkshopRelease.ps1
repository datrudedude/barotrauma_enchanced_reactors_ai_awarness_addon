function Get-ReleaseVersion([string] $Text, [switch] $Tag) {
    $prefix = ''
    if ($Tag) { $prefix = '(?:[A-Za-z]+(?:[-_][A-Za-z]+)*[-_]?)?' }
    if ($Text -cnotmatch ('\A' + $prefix + '(?<version>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))\z')) {
        throw 'Expected a three-part version, with an optional letter prefix for release tags.'
    }
    return [Version]::Parse($Matches.version)
}

function Get-ReleaseGitHubJson([string] $Path) {
    $headers = @{ Accept = 'application/vnd.github+json' }
    if ($env:GH_TOKEN) { $headers.Authorization = "Bearer $env:GH_TOKEN" }
    Invoke-RestMethod -Uri "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/$Path" -Headers $headers -TimeoutSec 20
}

function Get-WorkshopGitHubRelease {
    $version = Get-ReleaseVersion $env:RELEASE_TAG -Tag
    $release = Get-ReleaseGitHubJson "releases/tags/$([Uri]::EscapeDataString($env:RELEASE_TAG))"
    if ($release.draft -or $release.prerelease -or !$release.published_at -or $release.tag_name -cne $env:RELEASE_TAG) {
        throw 'Select a published stable GitHub Release.'
    }

    $tagRef = "refs/tags/$env:RELEASE_TAG"
    $references = @(git -C $repoRoot ls-remote --exit-code origin $tagRef "$tagRef^{}")
    if ($LASTEXITCODE -ne 0 -or ($references[-1] -split '\s+')[0] -cne $env:GITHUB_SHA) {
        throw 'The release tag must point to the commit being built.'
    }
    return [pscustomobject]@{ Version = $version; Notes = [string]$release.body; Assets = $release.assets }
}

function Assert-WorkshopMainTip {
    $main = git -C $repoRoot ls-remote --exit-code origin refs/heads/main
    if ($LASTEXITCODE -ne 0 -or ($main -split '\s+')[0] -cne $env:GITHUB_SHA) {
        throw 'This run is no longer at the tip of main.'
    }
}

function Get-AddonAssemblyPaths {
    foreach ($platform in 'Windows', 'Linux') {
        foreach ($target in 'Client', 'Server') {
            "$platform/$target/EnhancedReactorAI.$target.dll"
        }
    }
}

function Assert-AddonAssemblyVersions([string] $Package, [Version] $Version) {
    foreach ($path in Get-AddonAssemblyPaths) {
        $assembly = Join-Path $Package $path
        $compiledVersion = [Reflection.AssemblyName]::GetAssemblyName($assembly).Version
        if ($compiledVersion -ne $Version) {
            throw "$path version is $compiledVersion, expected $Version."
        }
    }
}

function Get-WorkshopPackageHash([string] $Package, [switch] $RequireAddonLayout) {
    $root = Get-Item -LiteralPath $Package -Force
    $items = @(Get-ChildItem -LiteralPath $root.FullName -Force -Recurse)
    if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
        throw 'The Workshop package must be a directory without symbolic links or junctions.'
    }
    [string[]] $paths = @($items | Where-Object { !$_.PSIsContainer } | ForEach-Object {
        $_.FullName.Substring($root.FullName.Length + 1).Replace('\', '/')
    })
    if (!$paths.Count) { throw 'The Workshop package is empty.' }
    if ($RequireAddonLayout) {
        $assemblies = @(Get-AddonAssemblyPaths)
        $expected = @('filelist.xml', 'PluginInfo.xml', 'Orders.xml', 'Radiation.png',
            'Text/English.xml', 'Text/Russian.xml') + $assemblies
        $differences = Compare-Object -ReferenceObject $expected -DifferenceObject $paths -CaseSensitive
        if ($differences) {
            $differences | Format-Table | Out-String | Write-Host
            throw 'The release package contains unexpected files or is missing required files.'
        }
        $pluginInfo = [xml](Get-Content -LiteralPath (Join-Path $root.FullName 'PluginInfo.xml') -Raw -Encoding UTF8)
        $registered = @($pluginInfo.SelectNodes('/PluginInfo/MainAssemblyInfo') | ForEach-Object {
            $entry = $_
            "$($entry.platforms)/$($entry.targets)/EnhancedReactorAI.$($entry.targets).dll"
            if ($entry.assemblypath -cne "%ModDir%/$($entry.platforms)/$($entry.targets)/EnhancedReactorAI.$($entry.targets).dll") {
                throw "PluginInfo.xml has an unexpected assembly path: $($entry.assemblypath)"
            }
        })
        if (Compare-Object -ReferenceObject $assemblies -DifferenceObject $registered -CaseSensitive) {
            throw 'PluginInfo.xml must register the Windows and Linux client and server DLLs.'
        }
    }
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $entries = foreach ($path in $paths) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $root.FullName $path)).Hash.ToLowerInvariant()
        "$hash  $path"
    }
    Get-ReleaseTextHash (($entries -join "`n") + "`n")
}

function Get-ReleaseTextHash([string] $Text) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try {
        [BitConverter]::ToString($algorithm.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '').ToLowerInvariant()
    } finally {
        $algorithm.Dispose()
    }
}

function New-AddonReleaseArchive([string] $Package, [string] $Archive) {
    $root = (Resolve-Path -LiteralPath $Package).ProviderPath
    [string[]] $paths = @(Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object {
        $_.FullName.Substring($root.Length + 1).Replace('\', '/')
    })
    [Array]::Sort($paths, [StringComparer]::Ordinal)

    $zip = [IO.Compression.ZipFile]::Open($Archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($path in $paths) {
            $entry = $zip.CreateEntry("EnhancedReactorAIMod/$path", [IO.Compression.CompressionLevel]::Optimal)
            # A rebuild of the same package must not change the archive digest just because file timestamps changed.
            $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $source = [IO.File]::OpenRead((Join-Path $root $path))
            try {
                $destination = $entry.Open()
                try { $source.CopyTo($destination) } finally { $destination.Dispose() }
            } finally {
                $source.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
    }
}

function Test-AddonReleaseAsset($Release, [string] $Name, [string] $Digest) {
    $assets = @($Release.Assets | Where-Object { $_.name -ceq $Name })
    if (!$assets.Count) { return $false }
    if ($assets.Count -ne 1 -or $assets[0].state -cne 'uploaded' -or $assets[0].digest -cne $Digest) {
        throw "GitHub Release already has an asset named $Name that does not match this archive. It will not be overwritten."
    }
    return $true
}

function Get-WorkshopSourceFingerprint([string] $Commit) {
    $files = git -C $repoRoot -c core.quotePath=false ls-tree -r --full-tree $Commit -- mod src Directory.Build.props Directory.Build.targets Directory.Packages.props NuGet.Config global.json
    if ($LASTEXITCODE -ne 0 -or !$files) { throw 'Could not read the addon source tree.' }
    $inputs = foreach ($file in $files) {
        $path = ($file -split "`t", 2)[1]
        if ($path -in 'mod/filelist.xml', 'src/Directory.Build.targets') {
            $content = git -C $repoRoot show "${Commit}:$path"
            if ($LASTEXITCODE -ne 0) { throw "Could not read $path from the source tree." }
            $xml = [xml]($content -join "`n")
            if ($path -eq 'mod/filelist.xml') {
                $xml.DocumentElement.RemoveAttribute('modversion')
                $xml.DocumentElement.RemoveAttribute('steamworkshopid')
            } else {
                foreach ($node in $xml.SelectNodes('/Project/PropertyGroup/Version')) {
                    [void]$node.ParentNode.RemoveChild($node)
                }
            }
            "$(Get-ReleaseTextHash $xml.OuterXml)  $path"
        } else {
            # Git's blob ID includes binary inputs and is independent of checkout line endings.
            $file
        }
    }
    Get-ReleaseTextHash (($inputs -join "`n") + "`n")
}

function Get-WorkshopManifest([string] $Package) {
    [xml](Get-Content -LiteralPath (Join-Path $Package 'filelist.xml') -Raw -Encoding UTF8)
}

function Assert-WorkshopPackageVersion([xml] $Manifest, [string] $Package, [UInt64] $ItemId, [Version] $Version) {
    if ($Manifest.DocumentElement.GetAttribute('steamworkshopid') -cne "$ItemId" -or
        (Get-ReleaseVersion $Manifest.DocumentElement.GetAttribute('modversion')) -ne $Version) {
        throw 'The package Workshop ID or mod version differs from the requested release.'
    }
    $assemblyVersion = [Version]::new($Version.Major, $Version.Minor, $Version.Build, 0)
    Assert-AddonAssemblyVersions $Package $assemblyVersion
}

function Get-PublishedWorkshopPackage([string] $SteamDirectory, [UInt64] $ItemId, [string] $Revision) {
    $package = Receive-SteamWorkshopItem $SteamDirectory $ItemId
    if ((Get-InstalledWorkshopRevision $SteamDirectory $ItemId) -cne $Revision -or
        (Get-SteamWorkshopRevision $ItemId) -cne $Revision) {
        throw 'The downloaded Workshop package does not match the current Steam revision.'
    }
    $manifest = Get-WorkshopManifest $package
    $version = Get-ReleaseVersion $manifest.DocumentElement.GetAttribute('modversion')
    $hash = Get-WorkshopPackageHash $package
    $fingerprint = $null
    foreach ($comment in $manifest.SelectNodes('/ContentPackage/comment()')) {
        if ($comment.Value -cmatch '^ workshop-content-sha256:v1:([0-9a-f]{64}) $') {
            if ($fingerprint) { throw 'The published package contains multiple source fingerprints.' }
            $fingerprint = $Matches[1]
        }
    }
    # Bootstrap from the verified 0.3.10 Workshop package and its GitHub Actions artifact.
    if (!$fingerprint -and $ItemId -eq 3850605209 -and $hash -ceq 'e715d0f9ef09c0ecf4a10bc50646045cdec5f5a09bff669c0cf2107ec643b486') {
        $fingerprint = Get-WorkshopSourceFingerprint '7e109e2b0068970ac2c55c9f3f1e0572323cdacb'
    }
    return [pscustomobject]@{ Version = $version; Hash = $hash; Fingerprint = $fingerprint }
}

function Assert-NewWorkshopPackage([Version] $Version, [string] $Hash, $Published) {
    if ($Version -le $Published.Version) {
        throw "Release $Version must be newer than the published Workshop version $($Published.Version)."
    }
    if ($Hash -ceq $Published.Hash) { throw 'The package is identical to the published Workshop package.' }
}

function Assert-WorkshopApproval([string] $Fingerprint, $Published, [string] $Approval) {
    if ($Fingerprint -ceq $Published.Fingerprint -and $Approval -cne 'success') {
        throw 'An update with only a version change requires approval.'
    }
}

function Assert-WorkshopText([string] $Value) {
    if ($Value -match '[\x00-\x08\x0B\x0C\x0E-\x1F]') { throw 'Workshop metadata contains an unsupported control character.' }
}

function ConvertTo-WorkshopVdfValue([string] $Value) {
    Assert-WorkshopText $Value
    $Value.Replace("`r`n", "`n").Replace("`r", "`n").Replace('\', '\\').Replace('"', '\"')
}

function Get-WorkshopInlineText($Container) {
    $parts = foreach ($inline in $Container) {
        if ($inline -is [Markdig.Syntax.Inlines.ContainerInline]) {
            $label = Get-WorkshopInlineText $inline
            if ($inline -is [Markdig.Syntax.Inlines.LinkInline] -and $inline.Url -and $inline.Url -cne $label) {
                if ($label) { "$label ($($inline.Url))" } else { $inline.Url }
            } else {
                $label
            }
        } else {
            switch ($inline.GetType().Name) {
                'LineBreakInline' { "`n" }
                'CodeInline' { $inline.Content }
                'HtmlEntityInline' { $inline.Transcoded.ToString() }
                'HtmlInline' { if ($inline.Tag -match '^<br\s*/?>$') { "`n" } }
                'TaskList' { if ($inline.Checked) { '[x]' } else { '[ ]' } }
                default { $inline.ToString() }
            }
        }
    }
    return $parts -join ''
}

function Get-WorkshopBlockText($Block) {
    if ($Block -is [Markdig.Syntax.ListBlock]) {
        $number = [int]$Block.OrderedStart
        $items = foreach ($item in $Block) {
            $marker = if ($Block.IsOrdered) { "$number. " } else { '- ' }
            $indent = ' ' * $marker.Length
            $text = Get-WorkshopBlockText $item
            $marker + ($text -replace "`n(?!`n)", "`n$indent")
            $number++
        }
        if ($Block.IsLoose) { return $items -join "`n`n" }
        return $items -join "`n"
    }
    if ($Block -is [Markdig.Syntax.ContainerBlock]) {
        $separator = switch ($Block.GetType().Name) {
            'ListItemBlock' { if ($Block.Parent.IsLoose) { "`n`n" } else { "`n" } }
            'TableRow' { ' | ' }
            'Table' { "`n" }
            default { "`n`n" }
        }
        $parts = foreach ($child in $Block) {
            $text = Get-WorkshopBlockText $child
            if ($text) { $text }
        }
        return $parts -join $separator
    }
    if ($Block.Inline) { return Get-WorkshopInlineText $Block.Inline }
    if ($Block -is [Markdig.Syntax.HtmlBlock] -and $Block.Type -eq 'Comment') { return '' }
    if ($Block -is [Markdig.Syntax.LeafBlock]) { return $Block.Lines.ToString() }
    return ''
}

function ConvertTo-WorkshopPlainText([string] $Notes) {
    if ([string]::IsNullOrWhiteSpace($Notes)) { return '' }
    # Validate before parsing, since Markdown can discard or replace control characters.
    Assert-WorkshopText $Notes
    $markdown = ConvertFrom-Markdown -InputObject ($Notes -replace '\r\n?', "`n")
    return Get-WorkshopBlockText $markdown.Tokens
}

function Get-WorkshopChangeNote([string] $Notes, [Version] $Version) {
    $Notes = ConvertTo-WorkshopPlainText $Notes
    if ([string]::IsNullOrWhiteSpace($Notes)) { $Notes = "Version $Version" }
    ConvertTo-WorkshopVdfValue $Notes
}

function Wait-WorkshopPackage([string] $SteamDirectory, [UInt64] $ItemId, [string] $PreviousRevision,
    [Version] $Version, [string] $Hash, [int] $Attempts = 8, [int] $DelaySeconds = 15) {
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        if ($attempt -gt 1) { Start-Sleep -Seconds $DelaySeconds }
        try {
            $revision = Get-SteamWorkshopRevision $ItemId
            if ($revision -ne $PreviousRevision) {
                $published = Get-PublishedWorkshopPackage $SteamDirectory $ItemId $revision
                if ($published.Version -eq $Version -and $published.Hash -ceq $Hash) { return $revision }
            }
        } catch {
            Write-Host "Workshop confirmation attempt $attempt could not verify the downloaded package."
        }
    }
    throw 'Steam publication could not be confirmed. Check the live Workshop package before retrying.'
}
