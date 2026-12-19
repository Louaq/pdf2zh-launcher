$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$env:PYTHONUTF8 = '1'
$env:PYTHONNOUSERSITE = '1'
Remove-Item Env:PYTHONHOME, Env:PYTHONPATH -ErrorAction SilentlyContinue

function Write-LauncherEvent {
    param([string]$Event, [string]$Stage = '', [string]$Status = '', [string]$Message = '')
    $payload = @{ event = $Event }
    if ($Stage) { $payload.stage = $Stage }
    if ($Status) { $payload.status = $Status }
    if ($Message) { $payload.message = $Message }
    [Console]::WriteLine('@@PDF2ZH@@ ' + ($payload | ConvertTo-Json -Compress))
}

function Get-BundledEnvironmentFiles {
    $manifestPath = Join-Path $PSScriptRoot 'runtime-assets.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw 'Missing runtime-assets.json. Extract the complete launcher package.'
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $archiveAsset = $manifest.files | Where-Object { $_.name -like '*.tar.gz' } | Select-Object -First 1
    $wheelAsset = $manifest.files | Where-Object { $_.name -like '*.whl' } | Select-Object -First 1
    if (-not $archiveAsset -or -not $wheelAsset) {
        throw 'runtime-assets.json does not list the runtime archive and wheel.'
    }
    foreach ($asset in @($archiveAsset, $wheelAsset)) {
        $assetPath = Join-Path $PSScriptRoot $asset.name
        if (-not (Test-Path -LiteralPath $assetPath -PathType Leaf)) {
            throw "The bundled runtime file is missing: $($asset.name). Extract the complete launcher package."
        }
        $actual = (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash
        if ($actual -ine $asset.sha256) {
            throw "Bundled runtime verification failed for $($asset.name). Extract the complete launcher package again."
        }
    }
    $key = (($manifest.files | ForEach-Object { "$($_.name):$($_.sha256)" }) -join '|')
    return @{
        Archive = (Join-Path $PSScriptRoot $archiveAsset.name)
        Wheel = (Join-Path $PSScriptRoot $wheelAsset.name)
        Key = $key
    }
}

function Remove-OldRuntimeDirectories($runtimeRoot, $currentKey) {
    if (-not (Test-Path -LiteralPath $runtimeRoot -PathType Container)) {
        return
    }
    Get-ChildItem -LiteralPath $runtimeRoot -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $currentKey -and
            ($_.Name -match '^[0-9A-F]{12}$' -or $_.Name -match '^\.incomplete-[0-9A-F]{12}-[0-9A-Fa-f]{8}$') } |
        ForEach-Object {
            $oldDirectory = $_
            try {
                Remove-Item -LiteralPath $oldDirectory.FullName -Recurse -Force -ErrorAction Stop
                [Console]::WriteLine("[PDF2ZH] Removed old runtime directory: $($oldDirectory.Name)")
            } catch {
                [Console]::WriteLine("[PDF2ZH] Could not remove old runtime directory $($oldDirectory.Name): $($_.Exception.Message)")
            }
        }
}

function Read-RequirementsState($output, $exitCode) {
    $state = $null
    foreach ($line in $output) {
        if ($line -match '^PDF2ZH_REQUIREMENTS=(ready|version-mismatch|unavailable)$') {
            $state = $Matches[1]
        } else {
            [Console]::WriteLine($line)
        }
    }
    if ($exitCode -ne 0 -or -not $state) {
        throw 'Could not check the Server dependencies in the selected Python environment.'
    }
    return $state
}

function Start-WithBundledEnvironment {
    $probeScript = Join-Path $PSScriptRoot 'CheckRequirements.py'
    if (-not (Test-Path -LiteralPath $probeScript -PathType Leaf)) {
        throw 'Missing CheckRequirements.py. Extract the complete launcher package.'
    }
    [Console]::WriteLine('Verifying bundled runtime files...')
    $bundle = Get-BundledEnvironmentFiles
    $runtimeRoot = Join-Path $PSScriptRoot 'runtime'
    $identity = "$PSScriptRoot|$($bundle.Key)"
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $key = ([BitConverter]::ToString($sha.ComputeHash(
            [System.Text.Encoding]::UTF8.GetBytes($identity)))).Replace('-', '').Substring(0, 12)
    } finally {
        $sha.Dispose()
    }

    $prefix = Join-Path $runtimeRoot $key
    Remove-OldRuntimeDirectories $runtimeRoot $key
    $ready = Join-Path $prefix '.pdf2zh-runtime-ready'
    $extracted = Join-Path $prefix '.pdf2zh-extracted'
    $relocated = Join-Path $prefix '.pdf2zh-relocated'
    $python = Join-Path $prefix 'python.exe'
    $unpack = Join-Path $prefix 'Scripts\conda-unpack-script.py'
    $paths = @($prefix, (Join-Path $prefix 'Library\mingw-w64\bin'),
        (Join-Path $prefix 'Library\usr\bin'), (Join-Path $prefix 'Library\bin'),
        (Join-Path $prefix 'Scripts'), (Join-Path $prefix 'bin'))
    $env:PATH = ($paths -join ';') + ';' + $env:PATH
    Remove-Item Env:CONDA_EXE, Env:CONDA_PREFIX, Env:CONDA_DEFAULT_ENV, Env:VIRTUAL_ENV -ErrorAction SilentlyContinue
    $env:CONDA_PREFIX = $prefix

    $runtimeReady = (Test-Path -LiteralPath $ready -PathType Leaf) -and
        (Test-Path -LiteralPath $python -PathType Leaf)
    if (-not $runtimeReady -and (-not (Test-Path -LiteralPath $extracted -PathType Leaf) -or
        -not (Test-Path -LiteralPath $python -PathType Leaf) -or
        -not (Test-Path -LiteralPath $unpack -PathType Leaf))) {
        Write-LauncherEvent -Event stage -Stage extract -Status running
        New-Item -ItemType Directory -Path $runtimeRoot -Force | Out-Null
        if (Test-Path -LiteralPath $prefix) {
            $partialName = ".incomplete-$key-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
            Rename-Item -LiteralPath $prefix -NewName $partialName
        }
        New-Item -ItemType Directory -Path $prefix | Out-Null
        $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
        & $tar -xf $bundle.Archive -C $prefix
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $python -PathType Leaf) -or
            -not (Test-Path -LiteralPath $unpack -PathType Leaf)) {
            throw '无法解包内置运行环境。请检查磁盘空间和发布包完整性。'
        }
        New-Item -ItemType File -Path $extracted | Out-Null
    }
    Write-LauncherEvent -Event stage -Stage extract -Status done

    if (-not $runtimeReady -and -not (Test-Path -LiteralPath $relocated -PathType Leaf)) {
        Write-LauncherEvent -Event stage -Stage relocate -Status running
        & $python -I -u -X utf8 $unpack
        if ($LASTEXITCODE -ne 0) {
            throw '无法修正内置 Python 环境的路径。请查看前面的日志。'
        }
        New-Item -ItemType File -Path $relocated | Out-Null
    }
    Write-LauncherEvent -Event stage -Stage relocate -Status done

    Write-LauncherEvent -Event stage -Stage dependencies -Status running
    if (-not $runtimeReady) {
        & $python -I -u -X utf8 -m pip --isolated install --disable-pip-version-check --no-index --no-deps --prefix $prefix $bundle.Wheel
        if ($LASTEXITCODE -ne 0) {
            throw '内置 pypdf 安装失败。请查看前面的日志。'
        }
        New-Item -ItemType File -Path $ready -Force | Out-Null
    }

    $output = & $python -I -u -X utf8 $probeScript
    $state = Read-RequirementsState $output $LASTEXITCODE
    if ($state -eq 'unavailable') {
        throw 'The installed Server requires a dependency missing from the bundled Python environment.'
    }
    if ($state -eq 'version-mismatch') {
        [Console]::WriteLine('Continuing with the packaged versions. A newer runtime may be required for this Server release.')
    }
    Write-LauncherEvent -Event stage -Stage dependencies -Status done

    $warmed = Join-Path $prefix '.pdf2zh-assets-ready'
    if (-not (Test-Path -LiteralPath $warmed -PathType Leaf)) {
        $prepareAssets = Join-Path $PSScriptRoot 'Prepare-BundledAssets.py'
        & $python -I -u -X utf8 $prepareAssets $prefix
        if ($LASTEXITCODE -ne 0) {
            throw '模型或字体准备失败。恢复网络后点击「重试启动」，已完成的步骤会保留。'
        }
        New-Item -ItemType File -Path $warmed | Out-Null
    } else {
        Write-LauncherEvent -Event stage -Stage model -Status done
        Write-LauncherEvent -Event stage -Stage fonts -Status done
    }

    Write-LauncherEvent -Event stage -Stage server -Status running
    & $python -E -s -u -X utf8 server.py --reuse-running --update-mode=off --enable_venv=False
    exit $LASTEXITCODE
}

try {
    if (-not (Test-Path -LiteralPath 'server.py' -PathType Leaf) -or
        -not (Test-Path -LiteralPath 'requirements.txt' -PathType Leaf)) {
        throw 'Extract the complete launcher package, including its server directory.'
    }
    Start-WithBundledEnvironment
} catch {
    Write-LauncherEvent -Event error -Message $($_.Exception.Message)
    exit 1
}
