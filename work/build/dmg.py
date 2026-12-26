"""Build and verify the drag-install image in a private staging directory."""

import os
import platform
import subprocess
import sys
import tempfile
from contextlib import contextmanager
from pathlib import Path

# package.sh verifies these two build-only wheels before invoking the app's Python.
app, image, *wheels = map(Path, sys.argv[1:])
sys.path.extend(map(str, wheels))
from ds_store import DSStore
import mac_alias

stage = image.parent
background = ".background/Install.tiff"
volume = "/Volumes/Livenook"
positions = {"Livenook.app": (145, 186), "Applications": (455, 186)}
window = {
    "WindowBounds": "{{180, 140}, {600, 340}}",
    "ShowToolbar": False,
    "ShowStatusBar": False,
    "ShowPathbar": False,
    "ShowSidebar": False,
    "SidebarWidth": 180,
    "ContainerShowSidebar": False,
    "ShowTabView": False,
    "PreviewPaneVisibility": False,
}


def run(*args):
    subprocess.run(args, check=True)


@contextmanager
def mounted(path, mode):
    # Never recurse into a mount from a staging-directory cleanup handler.
    root = Path(tempfile.mkdtemp(prefix="livenook-install-")).resolve()
    try:
        run("hdiutil", "attach", "-quiet", "-noautoopen", "-nobrowse", mode, "-mountpoint", root, path)
        try:
            yield root
        finally:
            run("hdiutil", "detach", "-quiet", root)
    finally:
        if root.exists() and not root.is_mount():
            root.rmdir()


def populate(root):
    run("ditto", "--norsrc", app, root / app.name)
    (root / "Applications").symlink_to("/Applications")
    (root / background).parent.mkdir()
    run("ditto", stage / "background.tiff", root / background)
    # Finder uses both the legacy alias and the background bookmark. The staging
    # mount point will disappear, so preserve volume and file IDs, not its path.
    alias = mac_alias.Alias.for_file(str(root / background))
    alias.volume.posix_path = volume
    bookmark = mac_alias.Bookmark.for_file(str(root / background))
    bookmark[mac_alias.kBookmarkVolumePath] = volume
    bookmark[mac_alias.kBookmarkVolumeURL] = mac_alias.URL("file://" + volume)
    with DSStore.open(str(root / ".DS_Store"), "w+") as store:
        store["."]["vSrn"] = ("long", 1)
        store["."]["bwsp"] = window
        store["."]["icvl"] = ("type", b"icnv")
        store["."]["pBBk"] = bookmark
        store["."]["icvp"] = {
            "viewOptionsVersion": 1,
            "backgroundType": 2,
            "backgroundColorRed": 1.0,
            "backgroundColorGreen": 1.0,
            "backgroundColorBlue": 1.0,
            "backgroundImageAlias": alias.to_bytes(),
            "arrangeBy": "none",
            "showIconPreview": True,
            "showItemInfo": False,
            "labelOnBottom": True,
            "iconSize": 112.0,
            "textSize": 13.0,
            "gridSpacing": 100.0,
            "gridOffsetX": 0.0,
            "gridOffsetY": 0.0,
            "scrollPositionX": 0.0,
            "scrollPositionY": 0.0,
        }
        for name, point in positions.items():
            store[name]["Iloc"] = point


def verify(root):
    assert os.statvfs(root).f_flag & os.ST_RDONLY
    assert {p.name for p in root.iterdir() if not p.name.startswith(".")} == set(positions)
    assert os.readlink(root / "Applications") == "/Applications"
    assert (root / background).read_bytes() == (stage / "background.tiff").read_bytes()
    with DSStore.open(str(root / ".DS_Store"), "r") as store:
        assert store["."]["bwsp"] == window and store["."]["icvl"] == (b"type", b"icnv")
        for name, point in positions.items():
            assert store[name]["Iloc"] == point
        view = store["."]["icvp"]
        assert view["backgroundType"] == 2 and view["arrangeBy"] == "none"
        assert view["iconSize"] == 112.0 and view["textSize"] == 13.0
        assert all(view["backgroundColor" + color] == 1.0 for color in ("Red", "Green", "Blue"))
        alias = mac_alias.Alias.from_bytes(view["backgroundImageAlias"])
        assert alias.volume.posix_path == volume
        assert alias.target.posix_path == "/" + background
        assert alias.target.cnid == (root / background).stat().st_ino
        bookmark = store["."]["pBBk"]
        assert bookmark[mac_alias.kBookmarkVolumePath] == volume
        assert bookmark[mac_alias.kBookmarkPath] == list(Path(background).parts)
        assert bookmark[mac_alias.kBookmarkCNIDPath][-1] == alias.target.cnid
    run("codesign", "--verify", "--deep", "--strict", root / app.name)
    run("ditto", root / app.name, stage / "模拟 安装" / app.name)
    print("Read-only image, application signature, Applications link and Finder layout passed")


if __name__ == "__main__":
    assert __debug__ and app.name == "Livenook.app" and len(wheels) == 2
    raw = stage / "writable.dmg"
    payload = sum(p.stat().st_size for p in app.rglob("*") if p.is_file())
    # Allow room for allocation blocks and filesystem metadata before read-only compression.
    size_mb = payload * 5 // (4 * 1024**2) + 96
    if int(platform.mac_ver()[0].split(".")[0]) >= 27:
        run("diskutil", "image", "create", "blank", "--size", str(size_mb * 1024**2),
            "--fs", "APFS", "--volumeName", "Livenook", raw)
    else:
        run("hdiutil", "create", "-size", f"{size_mb}m", "-fs", "HFS+", "-volname", "Livenook", raw)
    with mounted(raw, "-readwrite") as root:
        populate(root)
    run("hdiutil", "convert", "-quiet", raw, "-format", "UDZO", "-o", image)
    run("hdiutil", "verify", "-quiet", image)
    with mounted(image, "-readonly") as root:
        verify(root)
