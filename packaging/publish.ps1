<#
.SYNOPSIS
    Publishes HELM (the app, "helm") and its collector ("helm-collector") as Native AOT binaries into one folder.

.DESCRIPTION
    Both binaries go into packaging/out/<runtime>, next to each other: the app finds the collector there.
    Native AOT compiles for the OS it runs on: win-x64 on Windows. Linux and macOS builds need their own OS
    (use publish.sh there; for Linux from Windows, see the Docker command in docs/collector.md).

.EXAMPLE
    pwsh packaging/publish.ps1
    pwsh packaging/publish.ps1 -Runtime win-arm64 -Output D:\helm
#>
[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$Output,
    # Optional semantic version (e.g. "0.2.0") embedded into AssemblyInformationalVersion for releases.
    [string]$Version,
    # Keeps intermediate files out of the project folders (parallel builds, CI).
    [string]$ArtifactsPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $PSScriptRoot "out\$Runtime" }

if ($Runtime -notlike 'win-*') {
    throw "Native AOT cannot cross-compile from Windows to $Runtime. Run packaging/publish.sh on Linux or macOS."
}

$env:DOTNET_CLI_UI_LANGUAGE = 'en'
foreach ($project in 'src\Helm.App\Helm.App.csproj', 'src\Helm.Collector\Helm.Collector.csproj') {
    Write-Host "Publishing $project for $Runtime ..."
    $extra = @()
    if ($ArtifactsPath) { $extra += @('--artifacts-path', $ArtifactsPath) }
    if ($Version) { $extra += "-p:Version=$Version" }
    dotnet publish (Join-Path $root $project) -r $Runtime -c $Configuration -o $Output --nologo @extra
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $project" }
}

Get-ChildItem $Output -Filter *.pdb | Remove-Item
Write-Host "Published to $Output"
Get-ChildItem $Output -File | Format-Table Name, @{ n = 'MiB'; e = { [math]::Round($_.Length / 1MB, 1) } }
