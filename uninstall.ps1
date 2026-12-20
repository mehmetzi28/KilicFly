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
if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA 'KilicFly'
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    Write-Host 'Removed KilicFly and its data (logbook, pilot, aircraft).'
} else {
    Write-Host 'Removed KilicFly. Your logbook is kept in %LOCALAPPDATA%\KilicFly.'
}
