# KilicFly launcher. The desktop and Start menu icons run this: if the code in your KilicFly folder changed
# since the last build, it quietly runs the tests and rebuilds, then starts the app. Your logbook, pilot and
# aircraft live in %LOCALAPPDATA%\KilicFly and are never touched. A failed update keeps the previous version.
param(
    [switch]$Force,        # rebuild even if nothing changed
    [switch]$NoStart,      # don't start the app afterwards (used by install.ps1)
    [switch]$Interactive   # show build output in the console instead of a small window
)
$ErrorActionPreference = 'Stop'
$home_ = $PSScriptRoot
$appDir = Join-Path $home_ 'app'
$exe = Join-Path $appDir 'KilicFly.exe'
$log = Join-Path $env:LOCALAPPDATA 'KilicFly\update.log'
New-Item -ItemType Directory -Force -Path (Split-Path $log) | Out-Null
# Keep the log small: only the last 300 lines once it passes 200 KB.
if ((Test-Path $log) -and (Get-Item $log).Length -gt 200KB) { Set-Content $log (Get-Content $log -Tail 300) }

function Write-Log($m) { Add-Content -Path $log -Value "$(Get-Date -Format s)  $m"; if ($Interactive) { Write-Host $m } }

function Show-Message($text, $icon = 'Information') {
    if ($Interactive) { Write-Host $text; return }
    Add-Type -AssemblyName System.Windows.Forms
    [void][System.Windows.Forms.MessageBox]::Show($text, 'KilicFly', 'OK', $icon)
}

# The SDK variables may be missing from a shell started from an icon: read them from the registry.
foreach ($name in 'MSFS2024_SDK', 'MSFS_SDK') {
    if (-not [Environment]::GetEnvironmentVariable($name)) {
        $v = [Environment]::GetEnvironmentVariable($name, 'User')
        if (-not $v) { $v = [Environment]::GetEnvironmentVariable($name, 'Machine') }
        if ($v) { [Environment]::SetEnvironmentVariable($name, $v) }
    }
}

function Get-SourceStamp($root) {
    $files = @(Get-ChildItem -Path (Join-Path $root 'src'), (Join-Path $root 'tests') -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })
    # The airport data and this launcher are copied by an update too.
    $files += @(Get-ChildItem -Path $root -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -eq '.props' -or $_.Name -in 'airports.csv', 'runways.csv', 'navaids.csv', 'launch.ps1' })
    $text = ($files | Sort-Object FullName | ForEach-Object { "$($_.FullName.Substring($root.Length))|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n"
    $sha = [System.Security.Cryptography.SHA256]::Create()
    [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))).Replace('-', '')
}

function Invoke-Dotnet($arguments, $what, $form) {
    $out = Join-Path $env:TEMP "kilicfly-$what.log"
    # Windows PowerShell turns dotnet's stderr lines into errors; don't let them stop the script.
    $ErrorActionPreference = 'Continue'
    if ($Interactive) {
        & dotnet @arguments 2>&1 | Tee-Object -FilePath $out | Out-Host
        return $LASTEXITCODE
    }
    # Start-Process joins the arguments with spaces, so quote each one in case a path has spaces.
    $quoted = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $p = Start-Process -FilePath 'dotnet' -ArgumentList $quoted -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    $null = $p.Handle # keeps the exit code readable after the process ends
    while (-not $p.HasExited) {
        if ($form) { [System.Windows.Forms.Application]::DoEvents() }
        Start-Sleep -Milliseconds 100
    }
    if ($p.ExitCode -ne 0) { Write-Log (Get-Content $out -Tail 30 | Out-String) }
    return $p.ExitCode
}

# Tell Windows the app file was replaced, and give it a moment. When the app opened in the same second as the
# swap, its taskbar button showed the default program picture until the next start.
function Update-ShellIcon($path) {
    try {
        Add-Type -Namespace KilicFly -Name Shell -MemberDefinition '[DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);'
        # SHCNE_UPDATEITEM, with SHCNF_PATHW + SHCNF_FLUSH: returns once Windows has handled it.
        [KilicFly.Shell]::SHChangeNotify(0x2000, 0x1005, $path, [IntPtr]::Zero)
        Start-Sleep -Seconds 2
    }
    catch { Write-Log "Could not refresh the icon: $_" } # only a picture: never stop the start for it
}

function Update-KilicFly {
    $sourceFile = Join-Path $home_ 'source.txt'
    if (-not (Test-Path $sourceFile)) { return }
    $root = (Get-Content $sourceFile -Raw).Trim()
    if (-not (Test-Path (Join-Path $root 'src\KilicFly.App'))) { Write-Log "Source folder $root not found; starting the installed version."; return }

    $stampFile = Join-Path $home_ 'build-stamp.txt'
    $stamp = Get-SourceStamp $root
    if (-not $Force -and (Test-Path $stampFile) -and (Test-Path $exe) -and ((Get-Content $stampFile -Raw).Trim() -eq $stamp)) { return }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Write-Log 'dotnet not found; cannot update.'; return }

    $form = $null
    if (-not $Interactive) {
        Add-Type -AssemblyName System.Windows.Forms
        $form = New-Object System.Windows.Forms.Form
        $form.Text = 'KilicFly'; $form.Width = 420; $form.Height = 120; $form.TopMost = $true
        $form.StartPosition = 'CenterScreen'; $form.FormBorderStyle = 'FixedDialog'; $form.ControlBox = $false
        $label = New-Object System.Windows.Forms.Label
        $label.Text = "Updating KilicFly with the latest changes.`nThis takes about a minute."
        $label.Dock = 'Fill'; $label.TextAlign = 'MiddleCenter'
        $form.Controls.Add($label); $form.Show(); [System.Windows.Forms.Application]::DoEvents()
    }
    try {
        Write-Log "Updating from $root"
        if ((Invoke-Dotnet @('test', (Join-Path $root 'tests\KilicFly.Tests'), '--nologo', '-v', 'q') 'test' $form) -ne 0) {
            Write-Log 'Tests failed; keeping the previous version.'
            Show-Message $(if (Test-Path $exe) { "The new KilicFly code didn't pass its tests, so the previous version starts instead.`nDetails: $log" } else { "The KilicFly code didn't pass its tests, so it can't start.`nDetails: $log" }) 'Warning'
            return
        }
        $staging = Join-Path $env:TEMP 'KilicFly-publish'
        if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
        if ((Invoke-Dotnet @('publish', (Join-Path $root 'src\KilicFly.App'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $staging, '--nologo', '-v', 'q') 'publish' $form) -ne 0) {
            Write-Log 'Build failed; keeping the previous version.'
            Show-Message $(if (Test-Path $exe) { "Updating KilicFly failed, so the previous version starts instead.`nDetails: $log" } else { "Building KilicFly failed, so it can't start.`nDetails: $log" }) 'Warning'
            return
        }
        # The SimConnect wrapper needs the native DLL beside the exe.
        if (-not (Test-Path (Join-Path $staging 'SimConnect.dll'))) {
            $sdk = if ($env:MSFS2024_SDK) { $env:MSFS2024_SDK } else { $env:MSFS_SDK }
            $native = Join-Path "$sdk" 'SimConnect SDK\lib\SimConnect.dll'
            if (Test-Path $native) { Copy-Item $native $staging }
        }
        foreach ($csv in 'airports.csv', 'runways.csv', 'navaids.csv') {
            if (Test-Path (Join-Path $root $csv)) { Copy-Item (Join-Path $root $csv) $staging }
        }
        # Swap the folders so a locked file can't leave you without any app: the old one comes back on failure.
        $old = "$appDir.old"
        if (Test-Path $old) { Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Path $appDir) { Rename-Item $appDir $old }
        try { Move-Item $staging $appDir }
        catch {
            if ((Test-Path $old) -and -not (Test-Path $appDir)) { Rename-Item $old $appDir }
            throw
        }
        if (Test-Path $old) { Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue }
        Set-Content -Path $stampFile -Value $stamp
        Update-ShellIcon $exe
        # The launcher updates itself too; the new copy is used from the next start.
        $newLauncher = Join-Path $root 'launch.ps1'
        if ((Test-Path $newLauncher) -and ((Get-FileHash $newLauncher).Hash -ne (Get-FileHash $PSCommandPath).Hash)) {
            Copy-Item $newLauncher $PSCommandPath -Force
        }
        Write-Log 'Updated.'
    }
    finally {
        if ($form) { $form.Close() }
    }
}

if (Get-Process -Name KilicFly -ErrorAction SilentlyContinue) {
    if (-not $NoStart) { Show-Message 'KilicFly is already running.' }
    exit 0
}
# A second click on the icon while the first is still updating must not build into the same folder.
$busy = New-Object System.Threading.Mutex($false, 'Local\KilicFly.Launcher')
try { $mine = $busy.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $mine = $true }
if (-not $mine) {
    if ($Interactive) { Write-Host 'KilicFly is being updated by its icon right now. Try again in a minute.'; exit 1 }
    exit 0
}
try { Update-KilicFly }
catch { Write-Log "Update error: $_"; if (-not (Test-Path $exe)) { Show-Message "KilicFly could not be built: $_" 'Error'; exit 1 } }
finally { $busy.ReleaseMutex() }

if (-not $NoStart -and (Test-Path $exe)) { Start-Process -FilePath $exe -WorkingDirectory $appDir }
