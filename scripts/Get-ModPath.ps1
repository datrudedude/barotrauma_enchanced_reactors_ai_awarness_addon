function Get-ModPath {
    param(
        [Parameter(Mandatory)]
        [string] $EnvironmentVariable,
        [Parameter(Mandatory)]
        [string] $PropertyName
    )

    $value = [Environment]::GetEnvironmentVariable($EnvironmentVariable)
    if ($value) { return $value }

    $path = Join-Path (Split-Path -Parent $PSScriptRoot) 'Directory.Build.local.props'
    if ($env:GITHUB_ACTIONS -eq 'true' -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { return }

    $settings = [xml](Get-Content -LiteralPath $path -Raw -Encoding UTF8)
    $property = $settings.SelectSingleNode("/Project/PropertyGroup/$PropertyName")
    if ($property) { return $property.InnerText.Trim() }
}
