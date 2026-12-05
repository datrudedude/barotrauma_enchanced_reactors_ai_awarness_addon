[CmdletBinding()]
param(
    [switch] $DedicatedServer,
    [switch] $IncludeWorkshop
)

$ErrorActionPreference = 'Stop'
$login = 'anonymous'
$appId = '1026340'
$steamDir = Join-Path $env:RUNNER_TEMP 'steamcmd'
$gameDir = Join-Path $env:RUNNER_TEMP 'Barotrauma'
$zip = Join-Path $env:RUNNER_TEMP 'steamcmd.zip'
Invoke-WebRequest 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip' -OutFile $zip
Expand-Archive -LiteralPath $zip -DestinationPath $steamDir

if (-not $DedicatedServer) {
    if (!$env:STEAM_USERNAME -or !$env:STEAM_CONFIG_VDF) {
        throw 'Set STEAM_USERNAME and STEAM_CONFIG_VDF in the workshop environment.'
    }
    $login = $env:STEAM_USERNAME
    $appId = '602960'
    New-Item -ItemType Directory -Path (Join-Path $steamDir 'config') -Force | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $steamDir 'config/config.vdf'),
        [Convert]::FromBase64String($env:STEAM_CONFIG_VDF))
    $env:STEAM_CONFIG_VDF = $null
}

$startup = @(
    '+@ShutdownOnFailedCommand', '1', '+@NoPromptForPassword', '1',
    '+@sSteamCmdForcePlatformType', 'windows', '+@sSteamCmdForcePlatformBitness', '64'
)
$commands = @('+force_install_dir', $gameDir, '+login', $login, '+app_info_update', '1', '+app_update', $appId)
if ($IncludeWorkshop) { $commands += @('+workshop_download_item', '602960', '3045796581') }
$commands += '+quit'

$steam = Join-Path $steamDir 'steamcmd.exe'
Push-Location -LiteralPath $steamDir
try {
    # Prime the app metadata in a separate session. A fresh SteamCMD can otherwise
    # report "Missing configuration" when app_update immediately follows login.
    $metadata = & $steam @startup +login $login +app_info_update 1 +app_info_print $appId +quit
    if (-not ($metadata -match ('\bAppID\s*:\s*' + $appId + ','))) {
        $metadata | Write-Host
        throw "SteamCMD did not return metadata for app $appId."
    }
    & $steam @startup @commands
    if ($LASTEXITCODE -ne 0) { throw "SteamCMD download failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}

$server = Get-Item -LiteralPath (Join-Path $gameDir 'DedicatedServer.dll')
$manifestPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'mod/filelist.xml'
$manifest = [xml](Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8)
$expectedVersion = $manifest.DocumentElement.GetAttribute('gameversion')
if ($server.VersionInfo.FileVersion -ne $expectedVersion) {
    throw "Steam installed Barotrauma $($server.VersionInfo.FileVersion), expected $expectedVersion."
}
if ($IncludeWorkshop) {
    $dependency = @($steamDir, $gameDir) | ForEach-Object {
        Join-Path $_ 'steamapps/workshop/content/602960/3045796581'
    } | Where-Object {
        Test-Path -LiteralPath (Join-Path $_ 'filelist.xml') -PathType Leaf
    } | Select-Object -First 1
    if (!$dependency) { throw 'SteamCMD did not download Enhanced Reactors.' }
    "ENHANCED_REACTORS_DIR=$dependency" >> $env:GITHUB_ENV
}
"BAROTRAUMA_DIR=$gameDir" >> $env:GITHUB_ENV
