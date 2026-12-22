# Removes the installed app and its icons. Your logbook stays in %LOCALAPPDATA%\KilicFly unless you pass -RemoveData.
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\KilicFly'),
    [switch]$RemoveData
)
$ErrorActionPreference = 'Stop'
if (Get-Process -Name KilicFly -ErrorAction SilentlyContinue) {
    Write-Host 'Close KilicFly first.' -ForegroundColor Yellow
    exit 1
}
foreach ($path in (Join-Path ([Environment]::GetFolderPath('Programs')) 'KilicFly.lnk'),
                  (Join-Path ([Environment]::GetFolderPath('Desktop')) 'KilicFly.lnk')) {
    if (Test-Path $path) { Remove-Item $path -Force }
}
# The tablet app that Flight options may have added to MSFS 2024
foreach ($cfg in (Join-Path $env:LOCALAPPDATA 'Packages\Microsoft.Limitless_8wekyb3d8bbwe\LocalCache\UserCfg.opt'),
                 (Join-Path $env:APPDATA 'Microsoft Flight Simulator 2024\UserCfg.opt')) {
    if (-not (Test-Path $cfg)) { continue }
    $line = Select-String -Path $cfg -Pattern '^\s*InstalledPackagesPath\s+"([^"]+)"' | Select-Object -First 1
    if (-not $line) { continue }
    foreach ($name in 'Community2024', 'Community') {
        $addon = Join-Path (Join-Path $line.Matches[0].Groups[1].Value $name) 'kilicfly-connector'
        if (Test-Path $addon) { Remove-Item $addon -Recurse -Force }
    }
}
if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA 'KilicFly'
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    Write-Host 'Removed KilicFly and its data (logbook, pilot, aircraft).'
} else {
    Write-Host 'Removed KilicFly. Your logbook is kept in %LOCALAPPDATA%\KilicFly.'
}
