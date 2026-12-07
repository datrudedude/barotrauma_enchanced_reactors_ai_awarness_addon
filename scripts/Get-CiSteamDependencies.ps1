[CmdletBinding()]
param(
    [switch] $DedicatedServer,
    [switch] $IncludeWorkshop,
    [switch] $ResolveCacheKeys
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SteamCmd.ps1')
$serverAppId = '1026340'
$gameAppId = '602960'
$workshopId = '3045796581'
$steamDir = Join-Path $env:RUNNER_TEMP 'steamcmd'
$steam = Get-SteamCmdPath $steamDir
$platform = if ($IsLinux) { 'linux' } else { 'windows' }
$serverDir = Join-Path $env:RUNNER_TEMP 'barotrauma-dedicated-server'
$clientDir = Join-Path $env:RUNNER_TEMP 'barotrauma-client'
$workshopDir = Join-Path $env:RUNNER_TEMP 'enhanced-reactors'
$startup = @(
    '+@ShutdownOnFailedCommand', '1', '+@NoPromptForPassword', '1',
    '+@sSteamCmdForcePlatformBitness', '64'
)

function Get-SteamAppInfo([string] $AppId, [string] $Login, [string] $Platform) {
    Push-Location -LiteralPath $steamDir
    try {
        # A separate login primes SteamCMD's metadata before app_update on a fresh install.
        $metadata = & $steam @startup +@sSteamCmdForcePlatformType $Platform +login $Login +app_info_update 1 +app_info_print $AppId +quit
        $metadata = $metadata -replace '\x1b\[[0-9;]*m'
        if (-not ($metadata -match ('\bAppID\s*:\s*' + $AppId + ','))) {
            $metadata | Write-Host
            throw "SteamCMD did not return metadata for app $AppId."
        }
        return ($metadata -join [Environment]::NewLine)
    } finally {
        Pop-Location
    }
}

function Receive-SteamGame([string] $AppId, [string] $Login, [string] $Platform, [string] $Destination) {
    Push-Location -LiteralPath $steamDir
    try {
        & $steam @startup +@sSteamCmdForcePlatformType $Platform +force_install_dir $Destination +login $Login +app_info_update 1 +app_update $AppId +quit
        if ($LASTEXITCODE -ne 0) { throw "SteamCMD download failed for $Platform ($LASTEXITCODE)." }
    } finally {
        Pop-Location
    }
}

function Get-InstalledServerBuild {
    $appManifest = Join-Path $serverDir "steamapps/appmanifest_$serverAppId.acf"
    if (Test-Path -LiteralPath $appManifest -PathType Leaf) {
        $match = [regex]::Match((Get-Content -LiteralPath $appManifest -Raw), '(?m)^\s*"buildid"\s*"([0-9]+)"')
        if ($match.Success) { return $match.Groups[1].Value }
    }
}

if ($ResolveCacheKeys) {
    if ($DedicatedServer) {
        try {
            Initialize-SteamCmd $steamDir
            $appInfo = Get-SteamAppInfo $serverAppId 'anonymous' $platform
            $build = [regex]::Match($appInfo, '(?m)^\s*"public"\s*\{[^{}]*?"buildid"\s*"([1-9][0-9]*)"')
            if ($build.Success) {
                "server_build=$($build.Groups[1].Value)" >> $env:GITHUB_OUTPUT
            } else {
                Write-Warning 'Steam did not return the public server build ID; bypassing its cache.'
            }
        } catch {
            Write-Warning 'Could not query the dedicated server build ID; bypassing its cache.'
        }
    }
    if ($IncludeWorkshop) {
        try {
            $revision = Get-SteamWorkshopRevision $workshopId
            "workshop_revision=$revision" >> $env:GITHUB_OUTPUT
        } catch {
            Write-Warning 'Could not query the Enhanced Reactors revision; bypassing its cache.'
        }
    }
    # The lookup can fall back to a download even if SteamCMD reports a failed metadata request.
    exit 0
}

$gameDir = $clientDir
$appId = $gameAppId
if ($DedicatedServer) {
    $gameDir = $serverDir
    $appId = $serverAppId
}
$serverDll = Join-Path $gameDir 'DedicatedServer.dll'
$workshopManifest = Join-Path $workshopDir 'filelist.xml'
$workshopRevisionFile = Join-Path $workshopDir '.workshop-revision'
$serverCacheUsable = $DedicatedServer -and $env:EXPECTED_SERVER_BUILD -and
    (Get-InstalledServerBuild) -eq $env:EXPECTED_SERVER_BUILD -and
    (Test-Path -LiteralPath $serverDll -PathType Leaf) -and
    (Test-Path -LiteralPath (Join-Path $serverDir 'Content/ContentPackages/Vanilla.xml') -PathType Leaf) -and
    (Test-Path -LiteralPath (Join-Path $serverDir 'Data') -PathType Container)
$downloadGame = -not $serverCacheUsable
$workshopCacheUsable = $IncludeWorkshop -and $env:EXPECTED_WORKSHOP_REVISION -and
    (Test-Path -LiteralPath $workshopManifest -PathType Leaf) -and
    (Test-Path -LiteralPath $workshopRevisionFile -PathType Leaf) -and
    (Get-Content -LiteralPath $workshopRevisionFile) -eq $env:EXPECTED_WORKSHOP_REVISION

if ($IncludeWorkshop) {
    $workshopFiles = $workshopDir
    if (-not $workshopCacheUsable) {
        $workshopFiles = Receive-SteamWorkshopItem $steamDir $workshopId
        if ($env:EXPECTED_WORKSHOP_REVISION -and -not (Test-Path -LiteralPath $workshopDir) -and
            (Get-InstalledWorkshopRevision $steamDir $workshopId) -eq $env:EXPECTED_WORKSHOP_REVISION) {
            Copy-Item -LiteralPath $workshopFiles -Destination $workshopDir -Recurse
            $env:EXPECTED_WORKSHOP_REVISION | Set-Content -LiteralPath $workshopRevisionFile -Encoding ASCII
            $workshopFiles = $workshopDir
            'workshop_cache_ready=true' >> $env:GITHUB_OUTPUT
        }
    } else {
        Write-Host 'Using cached Enhanced Reactors.'
    }
    "ENHANCED_REACTORS_DIR=$workshopFiles" >> $env:GITHUB_ENV
}

if ($downloadGame) {
    Initialize-SteamCmd $steamDir
    $login = 'anonymous'
    if (-not $DedicatedServer) {
        Set-SteamCmdLogin $steamDir
        $login = $env:STEAM_USERNAME
        $null = Get-SteamAppInfo $appId $login $platform
    } elseif (-not $env:EXPECTED_SERVER_BUILD) {
        $null = Get-SteamAppInfo $appId $login $platform
    }

    Receive-SteamGame $appId $login $platform $gameDir
}

$manifestPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'mod/filelist.xml'
$manifest = [xml](Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8)
$expectedVersion = $manifest.DocumentElement.GetAttribute('gameversion')

function Assert-GameVersion([string] $Directory, [string] $Assembly) {
    $file = Get-Item -LiteralPath (Join-Path $Directory "$Assembly.dll")
    if ($file.VersionInfo.FileVersion -ne $expectedVersion) {
        throw "$($file.FullName) has version $($file.VersionInfo.FileVersion), expected $expectedVersion."
    }
}

Assert-GameVersion $gameDir 'DedicatedServer'
if (-not $DedicatedServer) {
    $linuxClientDir = Join-Path $env:RUNNER_TEMP 'barotrauma-client-linux'
    $null = Get-SteamAppInfo $appId $login 'linux'
    Receive-SteamGame $appId $login 'linux' $linuxClientDir
    Assert-GameVersion $gameDir 'Barotrauma'
    Assert-GameVersion $linuxClientDir 'Barotrauma'
    Assert-GameVersion $linuxClientDir 'DedicatedServer'
    "BAROTRAUMA_LINUX_DIR=$linuxClientDir" >> $env:GITHUB_ENV
}
if ($serverCacheUsable) { Write-Host 'Using cached Barotrauma Dedicated Server.' }
if ($DedicatedServer -and $env:EXPECTED_SERVER_BUILD -and (Get-InstalledServerBuild) -eq $env:EXPECTED_SERVER_BUILD) {
    'server_cache_ready=true' >> $env:GITHUB_OUTPUT
}

"BAROTRAUMA_DIR=$gameDir" >> $env:GITHUB_ENV
