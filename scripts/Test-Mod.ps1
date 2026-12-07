[CmdletBinding()]
param(
    [string] $GameDir,
    [string] $EnhancedReactorsDir,
    [switch] $ServerOnly,
    [string] $LinuxGameDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Get-ModPath.ps1')
if (-not $GameDir) {
    $GameDir = Get-ModPath -EnvironmentVariable BAROTRAUMA_DIR -PropertyName BarotraumaDir
}
if (-not $GameDir) { throw 'Set BarotraumaDir in Directory.Build.local.props, set BAROTRAUMA_DIR or pass -GameDir.' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).ProviderPath
$server = Join-Path $GameDir 'DedicatedServer.dll'
if (-not (Test-Path -LiteralPath $server -PathType Leaf)) { throw "DedicatedServer.dll not found in $GameDir" }
if (-not $EnhancedReactorsDir) {
    $EnhancedReactorsDir = Get-ModPath -EnvironmentVariable ENHANCED_REACTORS_DIR -PropertyName EnhancedReactorsDir
}
if (-not $EnhancedReactorsDir -or
    -not (Test-Path -LiteralPath (Join-Path $EnhancedReactorsDir 'filelist.xml') -PathType Leaf)) {
    throw 'Set EnhancedReactorsDir in Directory.Build.local.props, set ENHANCED_REACTORS_DIR or pass -EnhancedReactorsDir. Use the folder containing filelist.xml.'
}
$EnhancedReactorsDir = (Resolve-Path -LiteralPath $EnhancedReactorsDir).ProviderPath

if ($ServerOnly -and $LinuxGameDir) { throw '-LinuxGameDir requires a full package build.' }
$project = Join-Path $repoRoot 'tests\OutpostScenarios\OutpostScenarios.csproj'
dotnet build $project --configuration Release --verbosity quiet -p:NuGetAudit=false "-p:BarotraumaDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw 'Could not compile the scenario runner.' }
$modPackage = Join-Path $repoRoot 'artifacts\Release\EnhancedReactorAIMod'
if ($ServerOnly) {
    $serverProject = Join-Path $repoRoot 'src\Server\EnhancedReactorAI.Server.csproj'
    dotnet build $serverProject --configuration Release "-p:BarotraumaDir=$GameDir"
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the server DLL under test.' }
    $modPackage = Join-Path $repoRoot 'mod'
} else {
    & (Join-Path $PSScriptRoot 'Build-Mod.ps1') -GameDir $GameDir -LinuxGameDir $LinuxGameDir
}

function Copy-ScenarioFiles([string] $source, [string] $destination) {
    robocopy $source $destination /E /R:0 /W:0 /NJH /NJS /NFL /NDL /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not copy $source (robocopy exit code $LASTEXITCODE)." }
}

$gameVersion = (Get-Item -LiteralPath $server).VersionInfo.FileVersion
$testRoot = Join-Path $repoRoot "artifacts\scenarios\$gameVersion"
if ($ServerOnly) {
    $testRoot = Join-Path $repoRoot "artifacts\scenarios\server-only\$gameVersion"
}
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
foreach ($folder in 'Content','Data') {
    Copy-ScenarioFiles (Join-Path $GameDir $folder) (Join-Path $testRoot $folder)
}
$workshopManifest = Join-Path $EnhancedReactorsDir 'filelist.xml'
$workshopHash = (Get-FileHash -LiteralPath $workshopManifest).Hash.Substring(0, 12)
$dependencyFolder = "LocalMods/EnhancedReactors-$workshopHash"
Copy-ScenarioFiles $EnhancedReactorsDir (Join-Path $testRoot $dependencyFolder)
$testPackage = Join-Path $testRoot 'LocalMods\EnhancedReactorAIMod'
Copy-ScenarioFiles $modPackage $testPackage
if ($ServerOnly) {
    $pluginInfoPath = Join-Path $testPackage 'PluginInfo.xml'
    $pluginInfo = [xml](Get-Content -LiteralPath $pluginInfoPath -Raw -Encoding UTF8)
    foreach ($entry in $pluginInfo.SelectNodes('/PluginInfo/MainAssemblyInfo[not(@platforms="Windows" and @targets="Server")]')) {
        [void]$entry.ParentNode.RemoveChild($entry)
    }
    $pluginInfo.Save($pluginInfoPath)

    $serverDll = Join-Path $repoRoot 'src\Server\bin\Windows\Release\net8.0\EnhancedReactorAI.Server.dll'
    $serverDir = Join-Path $testPackage 'Windows\Server'
    New-Item -ItemType Directory -Path $serverDir -Force | Out-Null
    Copy-Item -LiteralPath $serverDll -Destination $serverDir -Force
}

$saveDir = Join-Path $testRoot 'Saves'
New-Item -ItemType Directory -Path (Join-Path $saveDir 'Multiplayer') -Force | Out-Null
$xmlSaveDir = [Security.SecurityElement]::Escape($saveDir)
@"
<config version="$gameVersion" language="English" savepath="$xmlSaveDir">
  <contentpackages>
    <corepackage path="Content/ContentPackages/Vanilla.xml" />
    <regularpackages>
      <package path="$dependencyFolder/filelist.xml" />
      <package path="LocalMods/EnhancedReactorAIMod/filelist.xml" />
    </regularpackages>
  </contentpackages>
</config>
"@ | Set-Content -LiteralPath (Join-Path $testRoot 'config_player.xml') -Encoding UTF8
'Enhanced Reactor AI test environment' | Set-Content -LiteralPath (Join-Path $testRoot '.reactor-ai-test') -Encoding ASCII

$runner = Join-Path (Split-Path -Parent $project) 'bin\Windows\Release\net8.0\OutpostScenarios.dll'
Push-Location -LiteralPath $testRoot
try {
    dotnet $runner $GameDir
    if ($LASTEXITCODE -ne 0) { throw "Outpost scenarios failed (exit code $LASTEXITCODE)." }
}
finally {
    Pop-Location
}
