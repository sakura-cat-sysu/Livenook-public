#!/bin/bash
# Run from a graphical macOS session. Only the isolated QA app opens a window.
set -euo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin
unset __PYVENV_LAUNCHER__ PYTHONHOME PYTHONPATH
cd "$(dirname "$0")/../.."
rounds=${1:-1}
if [[ ! "$rounds" =~ ^([1-9]|10)$ ]]; then
    echo "Usage: bash work/build/acceptance.sh [1-10]" >&2
    exit 2
fi

for script in work/build/*.sh; do bash -n "$script"; done
plutil -lint work/src/Info.plist
xcrun swift-format lint --strict work/src/main.swift work/src/[[:upper:]]*.swift \
    work/build/PlaybackProbe.swift work/build/DiskBackground.swift
bash work/build/roomsqa.sh
work/integrated/Livenook.app/Contents/MacOS/Livenook
bash work/build/package.sh

stage=$(mktemp -d "$PWD/work/release/.playback.XXXXXXXX")
trap 'rm -rf "${stage:?}"' EXIT
version=$(plutil -extract CFBundleShortVersionString raw work/src/Info.plist)
ditto -x -k "work/release/Livenook-$version-arm64.zip" "$stage"
app="$stage/Livenook.app"
res="$app/Contents/Resources"
python="$res/python/bin/python3.14"
codesign --verify --deep --strict "$app"
for check in check_contracts checkinputs26 local_checks playback_checks; do
    "$python" -I -B -S "work/build/$check.py"
done

swiftc -swift-version 5 -target arm64-apple-macosx14.0 -O -module-cache-path "$PWD/work/build/modules" \
    -I "$res/include" -import-objc-header "$res/VLCBridge.h" -L "$app/Contents/Frameworks" \
    -lvlc -Xlinker -rpath -Xlinker "$app/Contents/Frameworks" \
    "$res/AdaptiveMediaInput.swift" work/build/PlaybackProbe.swift -o "$stage/decoder"
"$python" -I -B -S work/build/playback_benchmark.py "$stage/decoder" --rounds "$rounds" | tee "$stage/playback.log"
codesign --verify --deep --strict "$app"
mv "$stage/playback.log" work/release/playback.log
echo "macOS acceptance checks passed."
