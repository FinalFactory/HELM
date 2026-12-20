#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Stops and removes the "always on" helm-collector service. History and settings in %ProgramData%\HELM are kept.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$name = 'helm-collector'
if (Get-Service $name -ErrorAction SilentlyContinue) {
    Stop-Service $name -ErrorAction SilentlyContinue
    sc.exe delete $name | Out-Host
}

Remove-Item (Join-Path $env:ProgramFiles 'HELM\helm-collector.exe') -ErrorAction SilentlyContinue
Write-Host "Service removed. Delete $(Join-Path $env:ProgramData 'HELM') to remove its history and settings."
