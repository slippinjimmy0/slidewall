#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Removes SlideWall. Keeps the slideshows and settings unless -RemoveData is given.
#>
param(
    [string]$InstallDir = "C:\SlideWall",
    [switch]$RemoveData
)
$ErrorActionPreference = 'Stop'

if (Get-ScheduledTask -TaskName 'SlideWall' -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName 'SlideWall' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'SlideWall' -Confirm:$false
    Write-Host "Scheduled task removed"
}
Get-Process SlideWall -ErrorAction SilentlyContinue | Stop-Process -Force
Get-NetFirewallRule -DisplayName 'SlideWall control page' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Write-Host "Firewall rule removed"

if (Test-Path $InstallDir) {
    Start-Sleep -Seconds 1
    Get-ChildItem $InstallDir | Where-Object { $RemoveData -or $_.Name -ne 'data' } | Remove-Item -Recurse -Force
    if ($RemoveData) { Remove-Item $InstallDir -Recurse -Force; Write-Host "Program and data removed" }
    else { Write-Host "Program removed. Slideshows and settings kept in $InstallDir\data" }
}
