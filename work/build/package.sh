#!/bin/bash
# Local archive only. Never publish or update the repository's historical checksums.
set -euo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin
unset __PYVENV_LAUNCHER__ PYTHONHOME PYTHONPATH
cd "$(dirname "$0")/../.."
bash work/build/release.sh
output=work/release
app="$output/Livenook.app"
version=$(plutil -extract CFBundleShortVersionString raw "$app/Contents/Info.plist")
archive="Livenook-$version-arm64.zip"
image="Livenook-$version-arm64.dmg"
stage=$(mktemp -d "$PWD/$output/.archive.XXXXXXXX")
trap 'rm -rf "${stage:?}"' EXIT

cache="$PWD/work/build/cache"
source work/build/macos-download.sh
wheels=()
while read -r digest url; do
    name=${url##*/}
    fetch_macos_file "$name" "$digest" "$url"
    wheels+=("$cache/$name")
done < work/build/dmg-wheels.lock

ditto -c -k --norsrc --keepParent "$app" "$stage/$archive"
# Test the actual archive at a new path with spaces and non-ASCII characters.
unpacked="$stage/解压 测试"
ditto -x -k "$stage/$archive" "$unpacked"
copy="$unpacked/Livenook.app"
codesign --verify --deep --strict "$copy"
"$copy/Contents/Resources/python/bin/python3.14" -I -B -S work/build/check_macos.py "$copy" release
codesign --verify --deep --strict "$copy"
swift -module-cache-path "$PWD/work/build/modules" work/build/DiskBackground.swift "$stage/background.tiff"
"$app/Contents/Resources/python/bin/python3.14" -I -B -S work/build/dmg.py "$app" "$stage/$image" "${wheels[@]}"
installed="$stage/模拟 安装/Livenook.app"
diff -qr "$copy" "$installed"
codesign --verify --deep --strict "$installed"
"$installed/Contents/Resources/python/bin/python3.14" -I -B -S work/build/check_macos.py "$installed" release
codesign --verify --deep --strict "$installed"
(cd "$stage" && shasum -a 256 "$archive" "$image" > SHA256SUMS)
mv "$stage/$archive" "$stage/$image" "$stage/SHA256SUMS" "$output/"
(cd "$output" && shasum -a 256 -c SHA256SUMS)
echo "本地发行包 $output/$archive 和 $output/$image"
