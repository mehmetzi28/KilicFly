# KilicFly installer: builds the app from this folder and adds desktop and Start menu icons.
# Run it by double-clicking install.cmd. After that, the icon updates the app by itself whenever the code
# in this folder changes. Your logbook, pilot and aircraft live in %LOCALAPPDATA%\KilicFly and are never touched.
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\KilicFly'),
    [switch]$NoDesktopIcon
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if (Get-Process -Name KilicFly -ErrorAction SilentlyContinue) {
    Write-Host 'KilicFly is running. Close it (finish or abort your flight first), then run the installer again.' -ForegroundColor Yellow
    exit 1
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'The .NET SDK is needed to build KilicFly: https://dotnet.microsoft.com/download' -ForegroundColor Yellow
    exit 1
}

Write-Host "==> Installing into $Destination" -ForegroundColor Cyan
if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
Copy-Item (Join-Path $root 'launch.ps1') $Destination
Set-Content -Path (Join-Path $Destination 'source.txt') -Value $root

Write-Host '==> Running the tests and building (about a minute)' -ForegroundColor Cyan
& (Join-Path $Destination 'launch.ps1') -Force -NoStart -Interactive
$exe = Join-Path $Destination 'app\KilicFly.exe'
if (-not (Test-Path $exe)) { Write-Host 'Build failed, see the output above.' -ForegroundColor Red; exit 1 }

Write-Host '==> Adding icons' -ForegroundColor Cyan
$shell = New-Object -ComObject WScript.Shell
$links = @(Join-Path ([Environment]::GetFolderPath('Programs')) 'KilicFly.lnk')
if (-not $NoDesktopIcon) { $links += Join-Path ([Environment]::GetFolderPath('Desktop')) 'KilicFly.lnk' }
foreach ($path in $links) {
    $lnk = $shell.CreateShortcut($path)
    $lnk.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $lnk.Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$(Join-Path $Destination 'launch.ps1')`""
    $lnk.WorkingDirectory = $Destination
    $lnk.IconLocation = "$exe,0"
    $lnk.WindowStyle = 7 # minimised: no console flash
    $lnk.Description = 'KilicFly career mode for MSFS'
    $lnk.Save()
}

Write-Host ''
Write-Host 'KilicFly is installed. Start it from the desktop or the Start menu.' -ForegroundColor Green
Write-Host 'When the code in this folder changes, the icon rebuilds the app before starting it.'
