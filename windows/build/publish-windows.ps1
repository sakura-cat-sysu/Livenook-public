[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$DotnetExe = "",
    [switch]$RebuildPython,
    [switch]$SkipZip,
    [switch]$SkipInstaller,
    [string]$IsccExe = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = (Resolve-Path (Join-Path $scriptDir "..\..")).Path
$appProj = Join-Path $repoRoot "windows\App\Livenook.App.csproj"
$pythonStaging = Join-Path $scriptDir "staging\python-runtime"
$outRoot = Join-Path $scriptDir "out"
$bundleDir = Join-Path $outRoot "Livenook-win-x64"
$zipPath = Join-Path $outRoot "Livenook-$Version-win-x64-portable.zip"
$shaPath = Join-Path $outRoot "SHA256SUMS.txt"

function Resolve-Dotnet {
    param([string]$Preferred)
    if (-not [string]::IsNullOrWhiteSpace($Preferred) -and (Test-Path $Preferred)) {
        return $Preferred
    }

    $userDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if (Test-Path $userDotnet) {
        return $userDotnet
    }

    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    throw "Could not find dotnet.exe (.NET 10 SDK)."
}

function Find-Iscc {
    $candidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    return $null
}

$dotnet = Resolve-Dotnet -Preferred $DotnetExe
Write-Host "[P7] Using dotnet: $dotnet"

# 1. Ensure embedded Python 3.14 runtime is staged and synced with work/src/
$pythonExe = Join-Path $pythonStaging "python.exe"
if ($RebuildPython -or -not (Test-Path $pythonExe)) {
    Write-Host "[P7] Building embedded Python 3.14 runtime..."
    & (Join-Path $scriptDir "build-python-runtime.ps1") -OutputDir $pythonStaging
} else {
    Write-Host "[P7] Syncing work/src Python scripts into staging runtime..."
    & (Join-Path $scriptDir "build-python-runtime.ps1") -OutputDir $pythonStaging -SyncScriptsOnly
}

# 2. Clean output bundle directory and publish self-contained WinUI 3 win-x64
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null
if (Test-Path $bundleDir) {
    Remove-Item -Recurse -Force $bundleDir
}
New-Item -ItemType Directory -Force -Path $bundleDir | Out-Null

Write-Host "[P7] Publishing Livenook.App (Release, win-x64, Self-Contained)..."
& $dotnet publish $appProj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Platform=x64 `
    -p:Version=$Version `
    -p:PublishSingleFile=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $bundleDir `
    --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# 3. Bundle embedded Python runtime under <app>\python\
Write-Host "[P7] Bundling embedded Python runtime..."
$destPython = Join-Path $bundleDir "python"
Copy-Item -Path $pythonStaging -Destination $destPython -Recurse -Force
Get-ChildItem -Path $destPython -Recurse -Directory -Filter "__pycache__" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

# 4. Copy LICENSE and Windows NOTICE.txt
Copy-Item -Path (Join-Path $repoRoot "LICENSE") -Destination (Join-Path $bundleDir "LICENSE") -Force
Copy-Item -Path (Join-Path $scriptDir "NOTICE-windows.txt") -Destination (Join-Path $bundleDir "NOTICE.txt") -Force

# 5. Strip any stray PDB files and validate bundle contents
Get-ChildItem -Path $bundleDir -Recurse -File -Filter "*.pdb" | Remove-Item -Force -ErrorAction SilentlyContinue

if (Test-Path -Path (Join-Path $destPython "vendor\bin\*.exe") -PathType Leaf) {
    throw "Bundle validation failed: unexpected pip launchers in python\vendor\bin."
}

$requiredPaths = @(
    "Livenook.exe",
    "LICENSE",
    "NOTICE.txt",
    "libvlc\win-x64\libvlc.dll",
    "libvlc\win-x64\libvlccore.dll",
    "python\python.exe",
    "python\python314._pth",
    "python\app\bridge.py",
    "python\app\media_io.py",
    "python\app\live_status.py",
    "python\app\auth_live.py",
    "python\vendor\certifi\cacert.pem"
)
foreach ($rel in $requiredPaths) {
    $full = Join-Path $bundleDir $rel
    if (-not (Test-Path $full)) {
        throw "Bundle validation failed: missing required file '$rel'"
    }
}

$bundleStats = Get-ChildItem -Path $bundleDir -Recurse -File | Measure-Object -Property Length -Sum
$bundleMb = [Math]::Round($bundleStats.Sum / 1MB, 1)
Write-Host "[P7] Self-contained bundle ready: $bundleDir ($($bundleStats.Count) files, $bundleMb MB)"

$checksumEntries = New-Object System.Collections.Generic.List[string]

# 6. Create portable ZIP archive
if (-not $SkipZip) {
    if (Test-Path $zipPath) {
        Remove-Item -Force $zipPath
    }
    Write-Host "[P7] Creating portable ZIP: $zipPath"
    Compress-Archive -Path (Join-Path $bundleDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $zipHash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash.ToLowerInvariant()
    $checksumEntries.Add("$zipHash  $(Split-Path -Leaf $zipPath)")
    $zipMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Host "[P7] Portable ZIP ready: $zipPath ($zipMb MB, SHA-256: $zipHash)"
}

# 7. Compile Inno Setup per-user installer when ISCC.exe is installed
if (-not $SkipInstaller) {
    $iscc = if ($IsccExe) { (Resolve-Path -LiteralPath $IsccExe).Path } else { Find-Iscc }
    if ($iscc) {
        $issPath = Join-Path $scriptDir "Livenook.iss"
        Write-Host "[P7] Compiling per-user Inno Setup installer via $iscc..."
        & $iscc /Q "/DMyAppVersion=$Version" "/DSourceDir=$bundleDir" "/DOutputDir=$outRoot" $issPath
        if ($LASTEXITCODE -ne 0) {
            throw "ISCC.exe failed with exit code $LASTEXITCODE"
        }
        $setupExe = Join-Path $outRoot "Livenook-$Version-win-x64-setup.exe"
        if (-not (Test-Path -LiteralPath $setupExe -PathType Leaf)) { throw "Installer missing: $setupExe" }
        $setupHash = (Get-FileHash -Algorithm SHA256 -Path $setupExe).Hash.ToLowerInvariant()
        $checksumEntries.Add("$setupHash  $(Split-Path -Leaf $setupExe)")
        $setupMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 1)
        Write-Host "[P7] Installer ready: $setupExe ($setupMb MB, SHA-256: $setupHash)"
    } else {
        Write-Host "[P7] ISCC.exe (Inno Setup 6) not installed; skipped .exe installer build. Install Inno Setup 6 and re-run to produce Livenook-$Version-win-x64-setup.exe."
    }
}

if ($checksumEntries.Count -gt 0) {
    [System.IO.File]::WriteAllText(
        $shaPath,
        ($checksumEntries -join "`n") + "`n",
        (New-Object System.Text.UTF8Encoding($false))
    )
    Write-Host "[P7] Wrote checksums: $shaPath"
}
