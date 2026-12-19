param(
    [Parameter(Mandatory)][string] $Installer,
    [Parameter(Mandatory)][string] $Sha256,
    [Parameter(Mandatory)][int] $LauncherProcessId,
    [Parameter(Mandatory)][long] $LauncherStarted,
    [Parameter(Mandatory)][string] $Launcher
)

$ErrorActionPreference = 'Stop'
$updateLog = Join-Path (Split-Path -Parent $Installer) 'launcher-update.log'
$updateMutex = New-Object System.Threading.Mutex($false, 'Local\Pdf2zhLauncherAutoUpdate')
$ownsUpdate = $false

try {
    try {
        $ownsUpdate = $updateMutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
        $ownsUpdate = $true
    }
    if (-not $ownsUpdate) { exit 0 }

    $oldLauncher = Get-Process -Id $LauncherProcessId -ErrorAction SilentlyContinue
    if ($oldLauncher -and $oldLauncher.StartTime.ToUniversalTime().Ticks -eq $LauncherStarted) {
        if (-not $oldLauncher.WaitForExit(60000)) {
            throw 'The previous launcher process did not exit.'
        }
    }
    if ((Get-FileHash -LiteralPath $Installer -Algorithm SHA256).Hash -ine $Sha256) {
        throw 'The downloaded installer no longer matches its SHA-256 digest.'
    }

    $installerLog = Join-Path (Split-Path -Parent $Installer) 'inno-setup.log'
    $setupArguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NORESTARTAPPLICATIONS',
        '/SP-', ('/LOG="' + $installerLog + '"'))
    $setup = Start-Process -FilePath $Installer -ArgumentList $setupArguments -PassThru -Wait -WindowStyle Hidden
    if ($setup.ExitCode -ne 0) {
        throw "Installer exited with code $($setup.ExitCode). See $installerLog."
    }

    Add-Content -LiteralPath $updateLog -Value "[$(Get-Date -Format s)] Installed $(Split-Path -Leaf $Installer)."
    Start-Process -FilePath $Launcher -WorkingDirectory (Split-Path -Parent $Launcher)
} catch {
    Add-Content -LiteralPath $updateLog -Value "[$(Get-Date -Format s)] $($_.Exception.Message)"
    exit 1
} finally {
    if ($ownsUpdate) { $updateMutex.ReleaseMutex() }
    $updateMutex.Dispose()
}
