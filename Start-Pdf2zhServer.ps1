$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$env:PYTHONUTF8 = '1'
$env:PYTHONNOUSERSITE = '1'
Remove-Item Env:PYTHONHOME, Env:PYTHONPATH -ErrorAction SilentlyContinue

function Get-BundledEnvironmentFiles {
    @{
        Archive = Join-Path $PSScriptRoot 'RuntimeBundle.tar.gz'
        Wheel = Join-Path $PSScriptRoot 'pypdf-7.4.0-py3-none-any.whl'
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

function Get-RequirementsProbe {
    $check = @"
from importlib.metadata import PackageNotFoundError, version
from pathlib import Path

def check_requirements():
    try:
        import flask, pymupdf, toml
        from packaging.requirements import Requirement
        from pypdf import PdfReader
    except (ImportError, OSError) as error:
        print(f"Cannot import a Server dependency: {error}")
        return "unavailable"

    state = "ready"
    for line in Path("requirements.txt").read_text(encoding="utf-8-sig").splitlines():
        line = line.partition("#")[0].strip()
        if not line:
            continue
        requirement = Requirement(line)
        if requirement.marker and not requirement.marker.evaluate():
            continue
        try:
            installed = version(requirement.name)
        except PackageNotFoundError:
            print(f"Server dependency is missing: {requirement}.")
            return "unavailable"
        if not requirement.specifier.contains(installed, prereleases=True):
            print(f"Server declares {requirement}; the bundled environment has {installed}.")
            state = "version-mismatch"
    return state

print("PDF2ZH_REQUIREMENTS=" + check_requirements())
"@
    # Keep the embedded Python source safe for native command-line argument passing.
    $encodedCheck = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($check))
    return "exec(__import__('base64').b64decode('$encodedCheck'))"
}

function Start-WithBundledEnvironment {
    $bundle = Get-BundledEnvironmentFiles
    if (-not (Test-Path -LiteralPath $bundle.Archive -PathType Leaf) -or
        -not (Test-Path -LiteralPath $bundle.Wheel -PathType Leaf)) {
        throw 'The bundled runtime files are missing. Extract the complete launcher package.'
    }

    $runtimeRoot = Join-Path $PSScriptRoot 'runtime'
    $archive = Get-Item -LiteralPath $bundle.Archive
    $wheel = Get-Item -LiteralPath $bundle.Wheel
    # The key changes if the archive changes or the launcher is moved after prefix rewriting.
    $manifest = Join-Path $PSScriptRoot 'runtime-assets.json'
    if (Test-Path -LiteralPath $manifest -PathType Leaf) {
        $bundleVersion = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
    } else {
        $bundleVersion = "$($archive.Length)|$($archive.LastWriteTimeUtc.Ticks)|$($wheel.Name)"
    }
    $identity = "$PSScriptRoot|$bundleVersion"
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
        [Console]::WriteLine('[PDF2ZH_STAGE] extract running')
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
    [Console]::WriteLine('[PDF2ZH_STAGE] extract done')

    if (-not $runtimeReady -and -not (Test-Path -LiteralPath $relocated -PathType Leaf)) {
        [Console]::WriteLine('[PDF2ZH_STAGE] relocate running')
        & $python -I -u -X utf8 $unpack
        if ($LASTEXITCODE -ne 0) {
            throw '无法修正内置 Python 环境的路径。请查看前面的日志。'
        }
        New-Item -ItemType File -Path $relocated | Out-Null
    }
    [Console]::WriteLine('[PDF2ZH_STAGE] relocate done')

    [Console]::WriteLine('[PDF2ZH_STAGE] dependencies running')
    if (-not $runtimeReady) {
        & $python -I -u -X utf8 -m pip --isolated install --disable-pip-version-check --no-index --no-deps --prefix $prefix $bundle.Wheel
        if ($LASTEXITCODE -ne 0) {
            throw '内置 pypdf 安装失败。请查看前面的日志。'
        }
        New-Item -ItemType File -Path $ready -Force | Out-Null
    }

    $probe = Get-RequirementsProbe
    $output = & $python -I -u -X utf8 -c $probe
    $state = Read-RequirementsState $output $LASTEXITCODE
    if ($state -eq 'unavailable') {
        throw 'The installed Server requires a dependency missing from the bundled Python environment.'
    }
    if ($state -eq 'version-mismatch') {
        [Console]::WriteLine('Continuing with the packaged versions. A newer runtime may be required for this Server release.')
    }

    [Console]::WriteLine('[PDF2ZH_STAGE] dependencies done')

    $warmed = Join-Path $prefix '.pdf2zh-assets-ready'
    if (-not (Test-Path -LiteralPath $warmed -PathType Leaf)) {
        $prepareAssets = Join-Path $PSScriptRoot 'Prepare-BundledAssets.py'
        & $python -I -u -X utf8 $prepareAssets $prefix
        if ($LASTEXITCODE -ne 0) {
            throw '模型或字体准备失败。恢复网络后点击「重试启动」，已完成的步骤会保留。'
        }
        New-Item -ItemType File -Path $warmed | Out-Null
    } else {
        [Console]::WriteLine('[PDF2ZH_STAGE] model done')
        [Console]::WriteLine('[PDF2ZH_STAGE] fonts done')
    }

    [Console]::WriteLine('[PDF2ZH_STAGE] server running')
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
    [Console]::Error.WriteLine("[PDF2ZH_ERROR] $($_.Exception.Message)")
    exit 1
}
