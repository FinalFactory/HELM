<#
.SYNOPSIS
    Removes the "with session" autostart of helm-collector for the current user and stops the running collector.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'HELM collector' -ErrorAction SilentlyContinue
$exe = Join-Path $env:LOCALAPPDATA 'Programs\HELM\helm-collector.exe'
# The collector has no window to close; history is a memory-mapped file that Windows writes back on exit.
Get-Process helm-collector -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Remove-Item $exe -ErrorAction SilentlyContinue
Write-Host 'Autostart removed. History and settings in %LOCALAPPDATA%\HELM and %APPDATA%\HELM are kept.'
