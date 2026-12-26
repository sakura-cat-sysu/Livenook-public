#Requires -Version 5.1
param(
    [string]$PythonVersion = "3.14.6",
    [string]$OutputDir = "",
    [switch]$SyncScriptsOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$cacheDir = Join-Path $repoRoot "windows\build\out\cache"
$wheelsDir = Join-Path $cacheDir "wheels-$PythonVersion-win_amd64"
$stageDir = if ($OutputDir) { $OutputDir } else { Join-Path $repoRoot "windows\build\staging\python-runtime" }
$srcDir = Join-Path $repoRoot "work\src"

function Sync-RuntimeFiles {
    param([string]$RuntimeDir)

    # pip's console launchers embed the build host's Python path. Workers import
    # the packages directly. Clean cached runtimes as well as fresh installs.
    $vendorBin = Join-Path $RuntimeDir "vendor\bin"
    if (Test-Path -LiteralPath $vendorBin -PathType Container) {
        Get-ChildItem -LiteralPath $vendorBin -File -Filter "*.exe" -Force |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
    }

    $TargetAppDir = Join-Path $RuntimeDir "app"
    New-Item -ItemType Directory -Force -Path $TargetAppDir | Out-Null
    Copy-Item -Path (Join-Path $srcDir "*.py") -Destination $TargetAppDir -Force
    $oldRoutes = Join-Path $TargetAppDir "windows_stream.py"
    if (Test-Path -LiteralPath $oldRoutes -PathType Leaf) {
        Remove-Item -LiteralPath $oldRoutes -Force
    }
    Copy-Item -Path (Join-Path $srcDir "NOTICE.txt") -Destination $TargetAppDir -Force
    $targetRealUrl = Join-Path $TargetAppDir "realurl"
    if (Test-Path $targetRealUrl) {
        Remove-Item -Recurse -Force $targetRealUrl
    }
    Copy-Item -Path (Join-Path $srcDir "realurl") -Destination $targetRealUrl -Recurse -Force
    Get-ChildItem -Path $TargetAppDir -Recurse -Directory -Filter "__pycache__" |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

if ($SyncScriptsOnly) {
    $stagedPython = Join-Path $stageDir "python.exe"
    if (-not (Test-Path $stagedPython)) {
        throw "Staged Python runtime not found at $stageDir. Run build-python-runtime.ps1 without -SyncScriptsOnly first."
    }

    Sync-RuntimeFiles -RuntimeDir $stageDir
    Write-Output "Synced first-party Python scripts into $stageDir\app."
    return
}

New-Item -ItemType Directory -Force -Path $cacheDir, $wheelsDir | Out-Null

$embedZipName = "python-$PythonVersion-embed-amd64.zip"
$embedZipPath = Join-Path $cacheDir $embedZipName
$embedUrl = "https://www.python.org/ftp/python/$PythonVersion/$embedZipName"

if (-not (Test-Path $embedZipPath)) {
    Write-Output "Downloading $embedUrl ..."
    Invoke-WebRequest -UseBasicParsing -Uri $embedUrl -OutFile $embedZipPath
}

$embedSha = (Get-FileHash -Algorithm SHA256 -Path $embedZipPath).Hash.ToLowerInvariant()
Write-Output "Embeddable CPython zip: $embedZipName (SHA-256: $embedSha)"

$hostPython = @(
    (Join-Path $env:LOCALAPPDATA "Python\pythoncore-3.14-64\python.exe"),
    (Get-Command python3.14 -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $hostPython) {
    throw "Host CPython 3.14 x64 (for pip wheel resolution) was not found."
}

$reqFile = Join-Path $repoRoot "windows\build\requirements-windows.txt"

if (Test-Path $stageDir) {
    Remove-Item -Recurse -Force $stageDir
}
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
Expand-Archive -Path $embedZipPath -DestinationPath $stageDir -Force

$vendorDir = Join-Path $stageDir "vendor"
New-Item -ItemType Directory -Force -Path $vendorDir | Out-Null

Write-Output "Installing locked win_amd64 wheels into $vendorDir ..."
& $hostPython -m pip download --only-binary=:all: --no-deps --platform win_amd64 --python-version 3.14 --implementation cp --abi cp314 -r $reqFile -d $wheelsDir --quiet
if ($LASTEXITCODE -ne 0) { throw "pip download failed" }

& $hostPython -m pip install --no-index --find-links $wheelsDir --only-binary=:all: --no-deps --no-compile --target $vendorDir -r $reqFile --quiet
if ($LASTEXITCODE -ne 0) { throw "pip install into vendor failed" }

# Place pywin32 runtime DLLs alongside python.exe so isolated `-I -B -S` imports win32* without PATH or postinstall.
$pywinSys32 = Join-Path $vendorDir "pywin32_system32"
if (Test-Path $pywinSys32) {
    Copy-Item -Path (Join-Path $pywinSys32 "*.dll") -Destination $stageDir -Force
}

Sync-RuntimeFiles -RuntimeDir $stageDir

# Configure isolated search paths via python314._pth (no `import site` needed for `-I -B -S`).
$pthFile = Join-Path $stageDir "python314._pth"
$pthLines = @(
    "python314.zip",
    ".",
    "app",
    "vendor",
    "vendor\win32",
    "vendor\win32\lib",
    "vendor\Pythonwin"
)
[System.IO.File]::WriteAllText($pthFile, ($pthLines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))

$cacert = Join-Path $vendorDir "certifi\cacert.pem"
if (-not (Test-Path $cacert)) {
    throw "Missing certifi CA bundle at $cacert"
}

$wheelHashes = Get-ChildItem -Path $wheelsDir -Filter "*.whl" | Sort-Object Name | ForEach-Object {
    [ordered]@{
        file = $_.Name
        sha256 = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash.ToLowerInvariant()
        bytes = $_.Length
    }
}

$manifest = [ordered]@{
    pythonVersion = $PythonVersion
    embedZip = $embedZipName
    embedZipSha256 = $embedSha
    cacertRelative = "vendor/certifi/cacert.pem"
    wheels = @($wheelHashes)
}
$manifestPath = Join-Path $stageDir "manifest.json"
$manifestJson = ($manifest | ConvertTo-Json -Depth 4) + "`n"
[System.IO.File]::WriteAllText($manifestPath, $manifestJson.Replace("`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))

Write-Output "Embedded Python runtime ready at $stageDir ($($wheelHashes.Count) locked wheels)."
