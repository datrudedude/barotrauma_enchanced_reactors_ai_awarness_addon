[CmdletBinding()]
param(
    [switch] $DedicatedServer,
    [switch] $IncludeWorkshop,
    [switch] $ResolveCacheKeys
)

$ErrorActionPreference = 'Stop'
$serverAppId = '1026340'
$gameAppId = '602960'
$workshopId = '3045796581'
$steamDir = Join-Path $env:RUNNER_TEMP 'steamcmd'
$steam = Join-Path $steamDir 'steamcmd.exe'
$serverDir = Join-Path $env:RUNNER_TEMP 'barotrauma-dedicated-server'
$clientDir = Join-Path $env:RUNNER_TEMP 'barotrauma-client'
$workshopDir = Join-Path $env:RUNNER_TEMP 'enhanced-reactors'
$startup = @(
    '+@ShutdownOnFailedCommand', '1', '+@NoPromptForPassword', '1',
    '+@sSteamCmdForcePlatformType', 'windows', '+@sSteamCmdForcePlatformBitness', '64'
)

function Initialize-SteamCmd {
    if (Test-Path -LiteralPath $steam -PathType Leaf) { return }
    $zip = Join-Path $env:RUNNER_TEMP 'steamcmd.zip'
    Invoke-WebRequest 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip' -OutFile $zip -TimeoutSec 60
    Expand-Archive -LiteralPath $zip -DestinationPath $steamDir
}

function Get-SteamAppInfo([string] $AppId, [string] $Login) {
    Push-Location -LiteralPath $steamDir
    try {
        # A separate login primes SteamCMD's metadata before app_update on a fresh install.
        $metadata = & $steam @startup +login $Login +app_info_update 1 +app_info_print $AppId +quit
        if (-not ($metadata -match ('\bAppID\s*:\s*' + $AppId + ','))) {
            $metadata | Write-Host
            throw "SteamCMD did not return metadata for app $AppId."
        }
        return ($metadata -join [Environment]::NewLine)
    } finally {
        Pop-Location
    }
}

function Get-WorkshopRevision {
    try {
        $request = @{
            Method = 'Post'
            Uri = 'https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/'
            ContentType = 'application/x-www-form-urlencoded'
            Body = "itemcount=1&publishedfileids%5B0%5D=$workshopId"
            TimeoutSec = 20
        }
        $response = Invoke-RestMethod @request
        $item = $response.response.publishedfiledetails | Select-Object -First 1
        if ($item.result -eq 1 -and $item.publishedfileid -eq $workshopId -and $item.hcontent_file -match '^[1-9][0-9]*$') {
            return [string]$item.hcontent_file
        }
        Write-Warning 'Steam did not return an Enhanced Reactors revision; bypassing its cache.'
    } catch {
        Write-Warning 'Could not query the Enhanced Reactors revision; bypassing its cache.'
    }
}

function Get-InstalledServerBuild {
    $appManifest = Join-Path $serverDir "steamapps/appmanifest_$serverAppId.acf"
    if (Test-Path -LiteralPath $appManifest -PathType Leaf) {
        $match = [regex]::Match((Get-Content -LiteralPath $appManifest -Raw), '(?m)^\s*"buildid"\s*"([0-9]+)"')
        if ($match.Success) { return $match.Groups[1].Value }
    }
}

function Get-InstalledWorkshopRevision {
    $appManifest = Join-Path $steamDir "steamapps/workshop/appworkshop_$gameAppId.acf"
    if (Test-Path -LiteralPath $appManifest -PathType Leaf) {
        $manifest = Get-Content -LiteralPath $appManifest -Raw
        $installed = [regex]::Match($manifest, '"WorkshopItemsInstalled"\s*\{((?:[^{}]|\{[^{}]*\})*)\}')
        $item = [regex]::Match($installed.Groups[1].Value, ('"' + $workshopId + '"\s*\{[^{}]*?"manifest"\s*"([0-9]+)"'))
        if ($item.Success) { return $item.Groups[1].Value }
    }
}

if ($ResolveCacheKeys) {
    if ($DedicatedServer) {
        try {
            Initialize-SteamCmd
            $appInfo = Get-SteamAppInfo $serverAppId 'anonymous'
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
        $revision = Get-WorkshopRevision
        if ($revision) { "workshop_revision=$revision" >> $env:GITHUB_OUTPUT }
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
        Initialize-SteamCmd
        Push-Location -LiteralPath $steamDir
        try {
            $output = & $steam @startup +login anonymous +workshop_download_item $gameAppId $workshopId +quit
            $exitCode = $LASTEXITCODE
            $output | Write-Host
            # A fresh SteamCMD can report 7 after updating itself and completing the download.
            $confirmedDownload = $output -match ('^Success\. Downloaded item ' + $workshopId + ' to ')
            if ($exitCode -ne 0 -and ($exitCode -ne 7 -or -not $confirmedDownload)) {
                throw "Enhanced Reactors download failed ($exitCode)."
            }
        } finally {
            Pop-Location
        }
        $workshopFiles = Join-Path $steamDir "steamapps/workshop/content/$gameAppId/$workshopId"
        if (-not (Test-Path -LiteralPath (Join-Path $workshopFiles 'filelist.xml') -PathType Leaf)) {
            throw 'SteamCMD did not download Enhanced Reactors.'
        }
        if ($env:EXPECTED_WORKSHOP_REVISION -and -not (Test-Path -LiteralPath $workshopDir) -and
            (Get-InstalledWorkshopRevision) -eq $env:EXPECTED_WORKSHOP_REVISION) {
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
    Initialize-SteamCmd
    $login = 'anonymous'
    if (-not $DedicatedServer) {
        if (!$env:STEAM_USERNAME -or !$env:STEAM_CONFIG_VDF) {
            throw 'Set STEAM_USERNAME and STEAM_CONFIG_VDF in the workshop environment.'
        }
        $login = $env:STEAM_USERNAME
        New-Item -ItemType Directory -Path (Join-Path $steamDir 'config') -Force | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $steamDir 'config/config.vdf'),
            [Convert]::FromBase64String($env:STEAM_CONFIG_VDF))
        $env:STEAM_CONFIG_VDF = $null
        $null = Get-SteamAppInfo $appId $login
    } elseif (-not $env:EXPECTED_SERVER_BUILD) {
        $null = Get-SteamAppInfo $appId $login
    }

    Push-Location -LiteralPath $steamDir
    try {
        & $steam @startup +force_install_dir $gameDir +login $login +app_info_update 1 +app_update $appId +quit
        if ($LASTEXITCODE -ne 0) { throw "SteamCMD download failed ($LASTEXITCODE)." }
    } finally {
        Pop-Location
    }
}

$server = Get-Item -LiteralPath $serverDll
$manifestPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'mod/filelist.xml'
$manifest = [xml](Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8)
$expectedVersion = $manifest.DocumentElement.GetAttribute('gameversion')
if ($server.VersionInfo.FileVersion -ne $expectedVersion) {
    throw "Steam installed Barotrauma $($server.VersionInfo.FileVersion), expected $expectedVersion."
}
if ($serverCacheUsable) { Write-Host 'Using cached Barotrauma Dedicated Server.' }
if ($DedicatedServer -and $env:EXPECTED_SERVER_BUILD -and (Get-InstalledServerBuild) -eq $env:EXPECTED_SERVER_BUILD) {
    'server_cache_ready=true' >> $env:GITHUB_OUTPUT
}

"BAROTRAUMA_DIR=$gameDir" >> $env:GITHUB_ENV
