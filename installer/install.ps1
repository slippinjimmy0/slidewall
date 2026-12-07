#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs (or updates) SlideWall on the conference room PC.

.DESCRIPTION
  - Copies the program to C:\SlideWall (your slideshows and settings in C:\SlideWall\data are kept on update)
  - Opens the web control port in Windows Firewall
  - Stops the PC and monitors from sleeping
  - Creates a scheduled task that starts SlideWall when the display account signs in,
    and checks every minute that it's still running (restarting it if not)

  Run from an elevated PowerShell in the unzipped SlideWall folder:
      .\install.ps1 -User ConfRoom

.PARAMETER User
  The Windows account that signs in automatically on this PC and shows the slides.
  Defaults to the account running this script.

.PARAMETER Port
  Port for the control page (default 8080): http://<this-pc>:8080
#>
param(
    [string]$User = $env:USERNAME,
    [int]$Port = 8080,
    [string]$InstallDir = "C:\SlideWall"
)

$ErrorActionPreference = 'Stop'
$TaskName = 'SlideWall'
$source = Join-Path $PSScriptRoot 'app'
if (-not (Test-Path (Join-Path $source 'SlideWall.exe'))) { throw "Can't find app\SlideWall.exe next to this script. Run it from the unzipped SlideWall folder." }

# Resolve the account to its SID. Using the SID works for local, Microsoft and work accounts alike.
$me = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if ($User -eq $env:USERNAME) {
    $sid = $me.User.Value
    $account = $me.Name
} else {
    $account = if ($User -like '*\*') { $User } else { "$env:COMPUTERNAME\$User" }
    try { $sid = (New-Object System.Security.Principal.NTAccount($account)).Translate([System.Security.Principal.SecurityIdentifier]).Value }
    catch { throw "Windows doesn't know the account '$account'. Create it first, or pass -User with the right name." }
}
$isMe = $sid -eq $me.User.Value

Write-Host "Installing SlideWall for $account into $InstallDir (port $Port)" -ForegroundColor Cyan

# 1. Stop anything already running
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue }
Get-Process SlideWall -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

# 2. Copy the program (never touches the data folder)
New-Item -ItemType Directory -Force -Path $InstallDir, (Join-Path $InstallDir 'data') | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force
foreach ($f in 'README.md', 'uninstall.ps1') {
    if (Test-Path (Join-Path $PSScriptRoot $f)) { Copy-Item (Join-Path $PSScriptRoot $f) $InstallDir -Force }
}
# The display account needs to write slideshows, settings and logs, and to swap in new versions when it updates itself
& icacls $InstallDir /grant "*${sid}:(OI)(CI)M" /T /Q | Out-Null
Write-Host "  Program copied"

# 3. Firewall: let other PCs on the network reach the control page
Get-NetFirewallRule -DisplayName 'SlideWall control page' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'SlideWall control page' -Direction Inbound -Protocol TCP -LocalPort $Port `
    -Action Allow -Profile Any -Program (Join-Path $InstallDir 'SlideWall.exe') | Out-Null
Write-Host "  Firewall rule added for TCP $Port"

# 4. Never sleep, never turn the screens off (plugged in)
powercfg /change monitor-timeout-ac 0
powercfg /change standby-timeout-ac 0
powercfg /change hibernate-timeout-ac 0
Write-Host "  Sleep and screen timeout turned off"

# 5. Scheduled task: start at sign-in, re-check every minute, never time out
$exe = Join-Path $InstallDir 'SlideWall.exe'
$xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>Prime 19 Technologies</Author>
    <Description>Shows the conference room slideshows and keeps them running. Control page: http://$($env:COMPUTERNAME):$Port</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>$sid</UserId>
      <Delay>PT10S</Delay>
      <Repetition>
        <Interval>PT1M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$sid</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>999</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$exe</Command>
      <Arguments>--port $Port</Arguments>
      <WorkingDirectory>$InstallDir</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@
Register-ScheduledTask -TaskName $TaskName -Xml $xml -Force | Out-Null
Write-Host "  Scheduled task '$TaskName' registered (starts at sign-in, checks every minute)"

# 6. Start it now if we're signed in as the display account
if ($isMe) {
    Start-ScheduledTask -TaskName $TaskName
    Write-Host "  Started"
} else {
    Write-Host "  It will start the next time $account signs in." -ForegroundColor Yellow
}

Write-Host ""
$url = if ($Port -eq 80) { "http://$($env:COMPUTERNAME)" } else { "http://$($env:COMPUTERNAME):$Port" }
Write-Host "Done. Control page: $url  (first visit asks you to set a password)" -ForegroundColor Green
Write-Host "Still to do by hand (see README): automatic sign-in for $account, and open PowerPoint once to activate it."
