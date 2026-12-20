#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Run mode "always on": registers helm-collector as a Windows service that starts at boot.

.DESCRIPTION
    Copies helm-collector.exe to %ProgramFiles%\HELM (only administrators can change files there; a service binary
    in a user-writable folder would let that user run code as the service account), creates the service
    "helm-collector" with automatic start and restart on failure, and starts it.

    The service listens on %ProgramData%\HELM\collector.sock. Before the service starts, %ProgramData%\HELM is
    created (or taken over, when a user created it first: any user may create folders in %ProgramData%) with a
    protected ACL: SYSTEM and Administrators full control, the service account modify (LocalService), and
    authenticated users only the right to read the folder's permissions (no access to its files). Everything already
    in it gets Administrators as owner and only the folder's permissions. The socket file additionally grants
    authenticated users write access, which Windows requires to connect. The collector enforces the same ACL at every
    start and refuses to run in a folder that is a junction or link. Settings: %ProgramData%\HELM\settings.toml.
    History and log: %ProgramData%\HELM.

    By default clients can only read; they cannot change settings or modules, or end processes through the service
    (any local user may connect). -AcceptChanges lifts that.

.PARAMETER Account
    LocalSystem (default: elevated data such as all processes' details) or LocalService (least privilege).

.EXAMPLE
    # From an elevated PowerShell:
    packaging\windows\install-service.ps1
#>
[CmdletBinding()]
param(
    [string]$Collector = (Join-Path $PSScriptRoot '..\out\win-x64\helm-collector.exe'),
    [ValidateSet('LocalSystem', 'LocalService')]
    [string]$Account = 'LocalSystem',
    [switch]$AcceptChanges
)

$ErrorActionPreference = 'Stop'
$name = 'helm-collector'
$source = (Resolve-Path $Collector).Path
$target = Join-Path $env:ProgramFiles 'HELM'
New-Item -ItemType Directory -Force $target | Out-Null

if (Get-Service $name -ErrorAction SilentlyContinue) {
    Stop-Service $name -ErrorAction SilentlyContinue
    sc.exe delete $name | Out-Null
    Start-Sleep -Seconds 1
}

# The state folder belongs to the service before it starts (see the description).
$state = Join-Path $env:ProgramData 'HELM'
if (Test-Path -LiteralPath $state) {
    $item = Get-Item -LiteralPath $state -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "$state is a junction or symbolic link; remove it first."
    }
} else {
    New-Item -ItemType Directory -Path $state | Out-Null
}
# Owner Administrators for the folder and everything in it, then a protected ACL, then children inherit only.
icacls $state /setowner '*S-1-5-32-544' /T /C /Q | Out-Null
$grants = @('*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-11:(RC,RA,X)')
if ($Account -eq 'LocalService') { $grants += '*S-1-5-19:(OI)(CI)M' }
icacls $state /inheritance:r /grant:r @grants /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed to secure $state ($LASTEXITCODE)" }
Get-ChildItem -LiteralPath $state -Force | ForEach-Object { icacls $_.FullName /reset /T /C /Q | Out-Null }

Copy-Item $source $target -Force
$exe = Join-Path $target 'helm-collector.exe'
$arguments = '--run-mode always-on --service'
if ($AcceptChanges) { $arguments += ' --accept-changes' }

$obj = if ($Account -eq 'LocalService') { 'NT AUTHORITY\LocalService' } else { 'LocalSystem' }
sc.exe create $name binPath= "`"$exe`" $arguments" start= auto obj= $obj DisplayName= 'HELM collector' | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
sc.exe description $name 'Samples sensors and keeps the HELM history while no HELM window is open.' | Out-Null
sc.exe failure $name reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
Start-Service $name

Get-Service $name | Format-Table Name, Status, StartType
Write-Host "Socket: $(Join-Path $env:ProgramData 'HELM\collector.sock')  Log: $(Join-Path $env:ProgramData 'HELM\collector.log')"
