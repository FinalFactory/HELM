<#
.SYNOPSIS
    Run mode "with session": starts helm-collector at login for the current user (no administrator rights needed).

.DESCRIPTION
    Copies helm-collector.exe to %LOCALAPPDATA%\Programs\HELM, registers it in the current user's Run key
    (HKCU\Software\Microsoft\Windows\CurrentVersion\Run, value "HELM collector") and starts it now. The collector has
    no window; it listens on %LOCALAPPDATA%\HELM\collector.sock and logs to %LOCALAPPDATA%\HELM\collector.log.
    Set "Run mode: with session" in HELM's settings so the app expects it.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File packaging\windows\install-session-autostart.ps1
#>
[CmdletBinding()]
param(
    # The published collector (packaging/publish.ps1 writes it to packaging\out\win-x64).
    [string]$Collector = (Join-Path $PSScriptRoot '..\out\win-x64\helm-collector.exe')
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path $Collector).Path
$target = Join-Path $env:LOCALAPPDATA 'Programs\HELM'
New-Item -ItemType Directory -Force $target | Out-Null

# A running collector keeps its executable open: stop it before replacing the file.
Get-Process helm-collector -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq (Join-Path $target 'helm-collector.exe') } |
    Stop-Process -Force
Copy-Item $source $target -Force
$exe = Join-Path $target 'helm-collector.exe'

$command = "`"$exe`" --run-mode with-session"
Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'HELM collector' -Value $command
Start-Process -FilePath $exe -ArgumentList '--run-mode', 'with-session' -WindowStyle Hidden

Write-Host "Registered: $command"
Write-Host "Started. Log: $(Join-Path $env:LOCALAPPDATA 'HELM\collector.log')"
