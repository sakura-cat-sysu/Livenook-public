#!/bin/bash
set -euo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin
unset __PYVENV_LAUNCHER__ PYTHONHOME PYTHONPATH
cd "$(dirname "$0")/../.."
src=work/src
product=$(plutil -extract CFBundleExecutable raw "$src/Info.plist")
flags=(-swift-version 5)
case "${1:-release}" in
    release) output=work/release ;;
    qa) output=work/integrated
        flags+=(-D QA work/build/StatusQA.swift work/build/MediaInputQA.swift work/build/InteractionQA.swift) ;;
    *) echo "Usage: bash work/build/release.sh [release|qa]" >&2; exit 2 ;;
esac

# Never merge an existing bundle into a new one. Keep the last good build until validation passes.
mkdir -p "$output"
dest="$output/$product.app"
stage=$(mktemp -d "$PWD/$output/.build.XXXXXXXX")
cleanup() {
    if [[ -d "$stage/previous.app" && ! -e "$dest" ]]; then
        mv "$stage/previous.app" "$dest" || return 1
    fi
    rm -rf "${stage:?}"
}
trap cleanup EXIT
app="$stage/$product.app"
contents="$app/Contents"
resources="$contents/Resources"
mkdir -p "$contents/MacOS" "$resources"
swift -module-cache-path "$PWD/work/build/modules" "$src/icon.swift" "$src/Assets/AppIcon.png" "$stage/AppIcon.iconset"
iconutil -c icns -o "$resources/AppIcon.icns" "$stage/AppIcon.iconset"
iconutil -c iconset -o "$stage/Check.iconset" "$resources/AppIcon.icns"
for image in "$stage"/AppIcon.iconset/*.png; do
    if [[ ! -s "$stage/Check.iconset/${image##*/}" ]]; then
        echo "应用图标缺少尺寸：${image##*/}" >&2
        exit 1
    fi
done

bash work/build/macos-runtime.sh "$app"
swiftc -target arm64-apple-macosx14.0 -O -module-cache-path "$PWD/work/build/modules" \
    -I "$resources/include" -import-objc-header "$src/VLCBridge.h" -L "$contents/Frameworks" \
    -lvlc -Xlinker -rpath -Xlinker @executable_path/../Frameworks \
    "${flags[@]}" "$src"/main.swift "$src"/[[:upper:]]*.swift -o "$contents/MacOS/$product"
cp "$src"/*.{swift,h,py,txt} "$resources/"
ditto --norsrc "$src/realurl" "$resources/realurl"
find "$resources/realurl" -type f \( -name '*.py[co]' -o -name '.DS_Store' \) -delete
find "$resources/realurl" -depth -type d -name __pycache__ -empty -delete
cp "$src/Info.plist" "$contents/"
if [[ ${1:-release} == qa ]]; then
    plutil -replace CFBundleIdentifier -string local.sakura.livenook.testrooms "$contents/Info.plist"
fi

# Apply the same local identity to every nested binary before sealing the application.
find "$contents" -type f \( -name '*.dylib' -o -name '*.so' -o -name 'python3.14' \) -print0 |
while IFS= read -r -d '' lib; do
    if ! message=$(codesign --force --sign - --timestamp=none "$lib" 2>&1); then
        echo "$message" >&2
        exit 1
    fi
done
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"
"$resources/python/bin/python3.14" -I -B -S work/build/check_macos.py "$app" "${1:-release}"

if [[ -e "$dest" ]]; then mv "$dest" "$stage/previous.app"; fi
mv "$app" "$dest"
echo "构建完成 $dest"
