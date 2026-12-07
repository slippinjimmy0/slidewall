<#
.SYNOPSIS
  Builds the SlideWall packages:
    dist\SlideWall-<version>.zip      full install package (unzip on the display PC, run install.ps1 as administrator)
    dist\SlideWall-app-<version>.zip  just the program, used by the automatic updater

.PARAMETER Version
  Version to stamp on the build (e.g. 1.2.0). Defaults to <Version> in src\SlideWall.csproj.
  The GitHub release workflow passes the version from the tag (v1.2.0).
#>
param([string]$Version)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Version) {
    [xml]$proj = Get-Content "$root\src\SlideWall.csproj"
    $Version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
$Version = $Version.TrimStart('v', 'V')
$stage = "$root\dist\SlideWall"

if (Test-Path "$root\dist") { Remove-Item "$root\dist" -Recurse -Force }
dotnet publish "$root\src\SlideWall.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:Version=$Version -o "$stage\app" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

Copy-Item "$root\installer\install.ps1", "$root\installer\uninstall.ps1", "$root\installer\SETUP - START HERE.txt", "$root\README.md" $stage
Compress-Archive -Path "$stage\*" -DestinationPath "$root\dist\SlideWall-$Version.zip"
Compress-Archive -Path "$stage\app\*" -DestinationPath "$root\dist\SlideWall-app-$Version.zip"
Get-Item "$root\dist\*.zip" | ForEach-Object { Write-Host ("Built {0} ({1:N0} MB)" -f $_.FullName, ($_.Length / 1MB)) -ForegroundColor Green }
