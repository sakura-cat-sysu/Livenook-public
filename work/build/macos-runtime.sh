#!/bin/bash
# Invoked by release.sh in a fresh staging directory. Only the pinned Python runs pip.
set -euo pipefail
cd "$(dirname "$0")/../.."
cache="$PWD/work/build/cache"
stage=$(dirname "$1")
resources="$1/Contents/Resources"
frameworks="$1/Contents/Frameworks"
licenses="$resources/licenses"
if [[ ! -d "$resources" || -e "$frameworks" || -e "$resources/vendor" || -e "$stage/python" ]]; then
    echo "请使用 release.sh 在新建的临时目录中组装运行环境。" >&2
    exit 2
fi
mkdir -p "$cache" "$frameworks" "$licenses/python" "$licenses/vlc" "$stage/wheels"

source work/build/macos-download.sh
fetch() {
    local digest=$2 url=$3
    fetch_macos_file "$@"
    printf '%s  %s\n' "$digest" "$url" >> "$resources/runtime-lock.txt"
}

python=cpython-3.14.6+20260804-aarch64-apple-darwin-install_only_stripped.tar.gz
fetch "$python" e0d4e5066aef3248c22e08a07546bfd5edeaca904c91fadc296be720998ec2ec \
    "https://github.com/astral-sh/python-build-standalone/releases/download/20260804/${python/+/%2B}"
fetch python-build-standalone-20260804.tar.gz c5aed38c9892c77d0e061f41fed6370ee0fd18ff1ed05266f5381ba755a14395 \
    https://codeload.github.com/astral-sh/python-build-standalone/tar.gz/refs/tags/20260804
vlc=https://download.videolan.org/pub/videolan/vlc/3.0.24
fetch vlc-3.0.24-arm64.dmg 64a89d93cdd30b0e97131743e246373db82d6826ea882d265d46d74b136da2b7 \
    "$vlc/macosx/vlc-3.0.24-arm64.dmg"
fetch vlc-3.0.24.tar.xz e7cab503d1d7d5849b89d2cf0e1ee60d0ef6d012407791b644b9cfc0cc225fdf \
    "$vlc/vlc-3.0.24.tar.xz"
while read -r digest url; do
    name=${url##*/}
    fetch "$name" "$digest" "$url"
    # Do not let pip see unrelated or stale wheels in the cache.
    ln -s "$cache/$name" "$stage/wheels/$name"
done < work/build/macos-wheels.lock

tar -xzf "$cache/python-build-standalone-20260804.tar.gz" -C "$licenses/python" --strip-components 1 \
    'python-build-standalone-20260804/LICENSE*' python-build-standalone-20260804/python-licenses.rst
tar -xf "$cache/vlc-3.0.24.tar.xz" -C "$licenses/vlc" --strip-components 1 \
    vlc-3.0.24/COPYING vlc-3.0.24/COPYING.LIB vlc-3.0.24/AUTHORS

tar -xzf "$cache/$python" -C "$stage"
runtime="$resources/python"
mkdir -p "$runtime/bin" "$runtime/lib"
cp "$stage/python/bin/python3.14" "$runtime/bin/"
# This build statically links the interpreter. Exclude build tools and the unused Tcl/Tk stack.
"$stage/python/bin/python3.14" -I -B -S - "$runtime" <<'PY'
import shutil
import sys
from pathlib import Path

stdlib = Path(sys.prefix) / "lib/python3.14"
skip = shutil.ignore_patterns("site-packages", "config-3.14-darwin", "ensurepip", "idlelib",
                              "tkinter", "_tkinter.*", "__pycache__", "*.pyc")
shutil.copytree(stdlib, Path(sys.argv[1]) / "lib/python3.14", ignore=skip)
PY
PIP_CONFIG_FILE=/dev/null "$stage/python/bin/python3.14" -I -B -m pip --isolated --disable-pip-version-check \
    install --quiet --no-cache-dir --no-index --no-deps --only-binary=:all: --no-compile \
    --find-links "$stage/wheels" -r work/src/requirements.txt --target "$resources/vendor"
# Console entry points contain absolute shebangs. No CLI or shell completions are used by the workers.
rm -rf "$resources/vendor/bin" "$resources/vendor/share"

mount=$(mktemp -d "${TMPDIR:-/tmp}/livenook-vlc.XXXXXXXX")
trap 'rmdir "$mount"' EXIT
hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mount" "$cache/vlc-3.0.24-arm64.dmg"
trap 'hdiutil detach -quiet "$mount" && rmdir "$mount"' EXIT
mac="$mount/VLC.app/Contents/MacOS"
ditto --norsrc "$mac/lib" "$frameworks"
ditto --norsrc "$mac/plugins" "$frameworks/plugins"
# The VLC desktop UI and its notification module depend on Sparkle and Growl.
# AppKit renders the UI. The separate libvout_macosx plugin renders the video.
rm "$frameworks/plugins/libmacosx_plugin.dylib" "$frameworks/plugins/libosx_notifications_plugin.dylib"
# Blu-ray Java menus are unused by the FIFO player. JAR signatures rely on non-portable xattrs.
rm "$frameworks/plugins"/libbluray-*.jar
ditto --norsrc "$mac/include" "$resources/include"
