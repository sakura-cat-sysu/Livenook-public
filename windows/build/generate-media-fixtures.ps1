#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$outDir = Join-Path $repoRoot "windows\Tests\Fixtures\media"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

function Resolve-Tool([string]$name) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $wingetLink = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Links\$name.exe"
    if (Test-Path $wingetLink) { return $wingetLink }
    $wingetPkg = Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages") -Filter "$name.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($wingetPkg) { return $wingetPkg.FullName }
    throw "Required tool '$name' was not found in PATH or WinGet packages."
}

$ffmpeg = Resolve-Tool "ffmpeg"
$ffprobe = Resolve-Tool "ffprobe"

$flvPath = Join-Path $outDir "sample-h264-aac.flv"
$tsPath = Join-Path $outDir "sample-h264-aac.ts"

# Self-generated synthetic video (testsrc2 includes built-in visual frame counter & clock) + 440 Hz stereo audio.
# Keyframe every 1s (30 frames @ 30fps) so FLV random access and timeshift seeking work cleanly.
$commonArgs = @(
    "-y",
    "-hide_banner",
    "-loglevel", "error",
    "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=6",
    "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=6",
    "-map", "0:v:0", "-map", "1:a:0",
    "-c:v", "libx264",
    "-pix_fmt", "yuv420p",
    "-profile:v", "main",
    "-preset", "veryfast",
    "-g", "30",
    "-keyint_min", "30",
    "-sc_threshold", "0",
    "-b:v", "400k",
    "-c:a", "aac",
    "-ac", "2",
    "-ar", "48000",
    "-b:a", "96k"
)

& $ffmpeg @commonArgs -f flv $flvPath
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to generate FLV sample" }

& $ffmpeg @commonArgs -f mpegts $tsPath
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to generate TS sample" }

$checksumLines = @()
foreach ($file in @($flvPath, $tsPath)) {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $file).Hash.ToLowerInvariant()
    $name = Split-Path -Leaf $file
    $checksumLines += "$hash  $name"
    Write-Output "=== $name ==="
    & $ffprobe -hide_banner -v error -show_entries "format=format_name,duration,size,bit_rate:stream=index,codec_type,codec_name,profile,width,height,r_frame_rate,sample_rate,channels" -of default=noprint_wrappers=1 $file
    if ($LASTEXITCODE -ne 0) { throw "ffprobe failed on $name" }
}

$checksumPath = Join-Path $outDir "SHA256SUMS.txt"
[System.IO.File]::WriteAllText($checksumPath, ($checksumLines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
Write-Output "Wrote checksums to $checksumPath"
