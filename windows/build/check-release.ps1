#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateRange(1, 10)][int]$Rounds = 1,
    [string]$IsccExe = "",
    [switch]$TestInstaller
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$outDir = Join-Path $PSScriptRoot "out"
if ($TestInstaller -and ($env:GITHUB_ACTIONS -ne "true" -or $env:RUNNER_ENVIRONMENT -ne "github-hosted")) {
    throw "Installation tests require a disposable GitHub-hosted runner."
}
& "$PSScriptRoot\publish-windows.ps1" -IsccExe $IsccExe -SkipInstaller:(-not $TestInstaller)

$checksums = @(Get-Content -LiteralPath "$outDir\SHA256SUMS.txt")
if ($checksums.Count -ne (1 + [int]$TestInstaller.IsPresent) -or
    $checksums[0] -notmatch '^([0-9a-f]{64})  (Livenook-[0-9.]+-win-x64)-portable\.zip$') {
    throw "Missing or unexpected release checksum entries"
}
$baseName = $Matches[2]
$zip = Join-Path $outDir "$baseName-portable.zip"
if ((Get-FileHash -LiteralPath $zip).Hash -ne $Matches[1]) { throw "Portable ZIP checksum mismatch" }
if ($TestInstaller) {
    $setup = Join-Path $outDir "$baseName-setup.exe"
    if ($checksums[1] -ne "$((Get-FileHash -LiteralPath $setup).Hash)  $baseName-setup.exe") {
        throw "Installer checksum mismatch"
    }
}

$source = Join-Path $outDir "Livenook-win-x64"
$files = @(Get-ChildItem -LiteralPath $source -Recurse -Force -File)
function Test-BundleFiles([string]$Folder) {
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
        $copy = Join-Path $Folder $relative
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            throw "Release file mismatch: $relative"
        }
    }
    Write-Host "Verified $($files.Count) files in $Folder"
}

function Test-Playback([string]$Bundle, [int]$Count) {
    $env:SSL_CERT_FILE = Join-Path $Bundle "python\vendor\certifi\cacert.pem"
    $python = Join-Path $Bundle "python\python.exe"
    & $python -I -B -S -X utf8 "$PSScriptRoot\p2_checks.py"
    if ($LASTEXITCODE -ne 0) { throw "Packaged workers failed" }

    $probe = Join-Path $scratch ("probe-" + (Split-Path -Leaf $Bundle))
    & dotnet build "$PSScriptRoot\PlaybackProbe\PlaybackProbe.csproj" -c Release --nologo `
        "-p:BundleDir=$Bundle" -o $probe
    if ($LASTEXITCODE -ne 0) { throw "Playback probe build failed" }
    & $python -I -B -S -X utf8 "$repo\work\build\playback_benchmark.py" "$probe\PlaybackProbe.exe" --rounds $Count
    if ($LASTEXITCODE -ne 0) { throw "Playback failed in $Bundle" }
}

$scratch = Join-Path $env:TEMP ("Livenook QA " + [guid]::NewGuid().ToString("N").Substring(0, 8))
$bundle = Join-Path $scratch "app"
$previousCert = $env:SSL_CERT_FILE
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $bundle)
    if (@(Get-ChildItem -LiteralPath $bundle -Recurse -Force -File).Count -ne $files.Count) {
        throw "Portable ZIP file count mismatch"
    }
    Test-BundleFiles $bundle
    Test-Playback $bundle $Rounds

    if ($TestInstaller) {
        # Never install or uninstall on a developer's desktop. Only the disposable runner reaches here.
        $installed = Join-Path $env:LOCALAPPDATA "Programs\Livenook"
        $data = Join-Path $env:LOCALAPPDATA "Livenook"
        $shortcut = Join-Path ([Environment]::GetFolderPath("Programs")) "Livenook.lnk"
        $key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F6E1E59-2B4A-4C94-A123-7B7249F1C80E}_is1"
        foreach ($path in @($installed, $data, $shortcut, $key)) {
            if (Test-Path -LiteralPath $path) { throw "Expected a clean runner: $path" }
        }
        $flags = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-"
        $uninstall = Join-Path $installed "unins000.exe"
        function Install-Livenook {
            $result = Start-Process -FilePath $setup -ArgumentList $flags -Wait -PassThru
            if ($result.ExitCode -ne 0) { throw "Setup failed: $($result.ExitCode)" }
            foreach ($path in @($shortcut, $key, $uninstall)) {
                if (-not (Test-Path -LiteralPath $path)) { throw "Missing installed component: $path" }
            }
            Test-BundleFiles $installed
        }
        Install-Livenook
        Write-Host "Clean per-user installation passed"

        # Exercise replacement of obsolete launchers without touching real account files.
        New-Item -ItemType Directory -Force -Path "$data\accounts", "$installed\python\vendor\bin" | Out-Null
        $preserved = @("收藏夹.json", "弹幕设置.json", "播放器设置.json", "accounts\auth-bili.dat")
        $marker = [guid]::NewGuid().ToString()
        foreach ($file in $preserved) { Set-Content -LiteralPath "$data\$file" -Value $marker }
        function Assert-UserData {
            foreach ($file in $preserved) {
                if ((Get-Content -LiteralPath "$data\$file" -Raw).Trim() -ne $marker) {
                    throw "User data changed: $file"
                }
            }
        }
        $old = @("cffi-gen-src", "idna", "normalizer", "pywin32_postinstall", "pywin32_testall", "streamlink",
                 "streamlinkw", "wsdump")
        foreach ($name in $old) { Set-Content -LiteralPath "$installed\python\vendor\bin\$name.exe" -Value "old" }
        Set-Content -LiteralPath "$installed\python\app\bridge.py" -Value "# simulate stale worker"
        Install-Livenook
        foreach ($name in $old) {
            if (Test-Path -LiteralPath "$installed\python\vendor\bin\$name.exe") { throw "Old launcher: $name" }
        }
        Assert-UserData
        Write-Host "Reinstall, legacy launcher cleanup and user data preservation passed"
        Test-Playback $installed 1

        $result = Start-Process -FilePath $uninstall -ArgumentList $flags -Wait -PassThru
        if ($result.ExitCode -ne 0) { throw "Uninstall failed: $($result.ExitCode)" }
        foreach ($path in @($shortcut, $key, "$installed\Livenook.exe", "$installed\python\python.exe")) {
            if (Test-Path -LiteralPath $path) { throw "Uninstall left behind: $path" }
        }
        Assert-UserData
        Write-Host "Uninstall and user data preservation passed"
    }
} finally {
    $env:SSL_CERT_FILE = $previousCert
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
