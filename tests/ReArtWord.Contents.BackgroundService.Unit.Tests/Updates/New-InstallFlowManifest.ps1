[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $InstallerPath,
    [Parameter(Mandatory)][string] $PayloadRoot,
    [Parameter(Mandatory)][string] $EntryPoint,
    [Parameter(Mandatory)][string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'

# Linux と macOS では末尾の .CoreService もアセンブリ名に含まれます。
$assemblyName = $EntryPoint
if ($RuntimeIdentifier.StartsWith('win-') -and $EntryPoint.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
    $assemblyName = [IO.Path]::GetFileNameWithoutExtension($EntryPoint)
}
$assembly = Join-Path $PayloadRoot ($assemblyName + '.dll')
$buildVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion
if ([string]::IsNullOrWhiteSpace($buildVersion)) { throw "Missing build version: $assembly" }
$scripts = [IO.Path]::GetDirectoryName($InstallerPath)
& (Join-Path $scripts 'New-ReleaseManifest.ps1') -PayloadRoot $PayloadRoot -ReleaseId fixture -RuntimeIdentifier $RuntimeIdentifier -EntryPoint $EntryPoint -ExpectedBuildVersion $buildVersion
$manifest = Get-Content -LiteralPath (Join-Path $PayloadRoot 'release-manifest.json') -Raw | ConvertFrom-Json
if ($manifest.entryPoint -cne $EntryPoint -or $manifest.platform -cne $RuntimeIdentifier -or $manifest.expectedBuildVersion -cne $buildVersion) {
    throw "The offline manifest does not match $EntryPoint ($RuntimeIdentifier)."
}
