#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Push-Location $repoRoot
try {
    $dotnet = @(
        (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"),
        (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $dotnet) { throw "No .NET 10 SDK dotnet.exe found." }

    $python = @(
        (Join-Path $env:LOCALAPPDATA "Python\pythoncore-3.14-64\python.exe"),
        (Get-Command python3.14 -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $python) { throw "Official CPython 3.14 x64 not found." }

    $stagedRoot = Join-Path $repoRoot "windows\build\staging\python-runtime"
    $stagedPython = Join-Path $stagedRoot "python.exe"
    $stagedCacert = Join-Path $stagedRoot "vendor\certifi\cacert.pem"

    Write-Output "[1/5] Python contract check (check_contracts.py)"
    & $python -I -B -S -X utf8 work\build\check_contracts.py
    if ($LASTEXITCODE -ne 0) { throw "check_contracts.py failed" }

    Write-Output "[2/5] Staged Windows Python checks (checkinputs26.py & p2_checks.py)"
    if (Test-Path $stagedPython) {
        $prevSsl = $env:SSL_CERT_FILE
        try {
            if (Test-Path $stagedCacert) {
                $env:SSL_CERT_FILE = $stagedCacert
            }
            & $stagedPython -I -B -S -X utf8 work\build\checkinputs26.py
            if ($LASTEXITCODE -ne 0) { throw "checkinputs26.py failed" }
            & $stagedPython -I -B -S -X utf8 windows\build\p2_checks.py
            if ($LASTEXITCODE -ne 0) { throw "p2_checks.py failed" }
        } finally {
            $env:SSL_CERT_FILE = $prevSsl
        }
    } else {
        Write-Output "Staged Python runtime not present; skipped checkinputs26.py & p2_checks.py."
    }

    Write-Output "[3/5] Build Windows solution x64 (Core, Platform, App, Tests)"
    & $dotnet build windows\Livenook.sln -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

    Write-Output "[4/5] Run Windows offline protocol and fixture tests (x64)"
    & $dotnet test windows\Tests\Livenook.Tests.csproj --no-build -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed" }

    Write-Output "[5/5] Git whitespace and conflict check"
    git diff --check
    if ($LASTEXITCODE -ne 0) { throw "git diff --check failed" }
    git diff --cached --check
    if ($LASTEXITCODE -ne 0) { throw "git diff --cached --check failed" }

    Write-Output "All Windows offline checks passed."
} finally {
    Pop-Location
}
