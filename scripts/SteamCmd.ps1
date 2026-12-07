function Get-SteamCmdPath([string] $SteamDirectory) {
    $name = if ($IsLinux) { 'steamcmd.sh' } else { 'steamcmd.exe' }
    Join-Path $SteamDirectory $name
}

function Initialize-SteamCmd([string] $SteamDirectory) {
    $executable = Get-SteamCmdPath $SteamDirectory
    if (Test-Path -LiteralPath $executable -PathType Leaf) { return }

    New-Item -ItemType Directory -Path $SteamDirectory -Force | Out-Null
    if ($IsLinux) {
        $archive = Join-Path $SteamDirectory 'steamcmd.tar.gz'
        Invoke-WebRequest 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz' -OutFile $archive -TimeoutSec 60
        tar -xzf $archive -C $SteamDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract SteamCMD.' }
        return
    }
    $zip = Join-Path $SteamDirectory 'steamcmd.zip'
    Invoke-WebRequest 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip' -OutFile $zip -TimeoutSec 60
    Expand-Archive -LiteralPath $zip -DestinationPath $SteamDirectory -Force
}

function Set-SteamCmdLogin([string] $SteamDirectory) {
    if (!$env:STEAM_USERNAME -or !$env:STEAM_CONFIG_VDF) {
        throw 'Set STEAM_USERNAME and STEAM_CONFIG_VDF in the workshop environment.'
    }
    $config = Join-Path $SteamDirectory 'config'
    New-Item -ItemType Directory -Path $config -Force | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $config 'config.vdf'), [Convert]::FromBase64String($env:STEAM_CONFIG_VDF))
    $env:STEAM_CONFIG_VDF = $null
}

function Get-SteamWorkshopRevision([UInt64] $ItemId) {
    $request = @{
        Method = 'Post'
        Uri = 'https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/'
        ContentType = 'application/x-www-form-urlencoded'
        Body = "itemcount=1&publishedfileids%5B0%5D=$ItemId"
        TimeoutSec = 20
    }
    $response = Invoke-RestMethod @request
    $item = $response.response.publishedfiledetails | Select-Object -First 1
    if ($item.result -ne 1 -or $item.publishedfileid -ne "$ItemId" -or $item.consumer_app_id -ne 602960 -or
        $item.hcontent_file -notmatch '^[1-9][0-9]*$') {
        throw "Steam did not return the content revision for Workshop item $ItemId."
    }
    return [string]$item.hcontent_file
}

function Get-InstalledWorkshopRevision([string] $SteamDirectory, [UInt64] $ItemId) {
    $path = Join-Path (Get-SteamWorkshopInstallDir $SteamDirectory) 'steamapps/workshop/appworkshop_602960.acf'
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $manifest = Get-Content -LiteralPath $path -Raw
        $installed = [regex]::Match($manifest, '"WorkshopItemsInstalled"\s*\{((?:[^{}]|\{[^{}]*\})*)\}')
        $item = [regex]::Match($installed.Groups[1].Value, ('"' + $ItemId + '"\s*\{[^{}]*?"manifest"\s*"([0-9]+)"'))
        if ($item.Success) { return $item.Groups[1].Value }
    }
}

function Get-SteamWorkshopInstallDir([string] $SteamDirectory) {
    if ($IsLinux) { return (Join-Path $SteamDirectory 'workshop-download') }
    return $SteamDirectory
}

function Receive-SteamWorkshopItem([string] $SteamDirectory, [UInt64] $ItemId) {
    Initialize-SteamCmd $SteamDirectory
    $steam = Get-SteamCmdPath $SteamDirectory
    $installDir = Get-SteamWorkshopInstallDir $SteamDirectory
    $installArguments = @()
    if ($IsLinux) {
        # Without an install directory Linux SteamCMD uses ~/Steam instead.
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
        $installArguments = @('+force_install_dir', $installDir)
    }
    Push-Location -LiteralPath $SteamDirectory
    try {
        $output = & $steam '+@ShutdownOnFailedCommand' 1 '+@NoPromptForPassword' 1 @installArguments '+login' anonymous '+workshop_download_item' 602960 $ItemId '+quit'
        $exitCode = $LASTEXITCODE
        $output | Write-Host
        # A fresh SteamCMD can report 7 after updating itself and completing the download.
        $confirmed = ($output -replace '\x1b\[[0-9;]*m') -match ('^Success\. Downloaded item ' + $ItemId + ' to ')
        if (!$confirmed -or ($exitCode -ne 0 -and $exitCode -ne 7)) {
            throw "SteamCMD did not download Workshop item $ItemId (exit code $exitCode)."
        }
    } finally {
        Pop-Location
    }

    $package = Join-Path $installDir "steamapps/workshop/content/602960/$ItemId"
    if (!(Test-Path -LiteralPath (Join-Path $package 'filelist.xml') -PathType Leaf)) {
        throw "Workshop item $ItemId did not contain filelist.xml."
    }
    return $package
}
