"""Check a built or relocated app with its own isolated Python. No network, UI or user data."""

import filecmp
import json
import os
import plistlib
import re
import ssl
import subprocess
import sys
from importlib import metadata
from pathlib import Path


def check_code(contents, product):
    frameworks = contents / "Frameworks"
    for name in ("libavcodec", "libimem", "libvout_macosx", "libaccess_imem"):
        assert (frameworks / "plugins" / f"{name}_plugin.dylib").is_file(), name
    build_root = os.fsencode(Path(__file__).resolve().parents[2])
    for path in contents.rglob("*"):
        if path.is_symlink():
            assert path.resolve(strict=True).is_relative_to(contents), path
        assert path.name not in ("__pycache__", ".DS_Store", "direct_url.json", "LiveCompanion"), path
        assert path.suffix not in (".pyc", ".pyo"), path
        if path.is_file() and not path.is_symlink():
            assert build_root not in path.read_bytes(), f"Build directory leaked into {path}"

    code = [contents / "MacOS" / product, Path(sys.executable)]
    code.extend(p for p in contents.rglob("*.dylib") if not p.is_symlink())
    code.extend(contents.rglob("*.so"))
    # Inspect the arm64 slice even when a wheel is universal. Ignore dylib IDs, which are not loads.
    for start in range(0, len(code), 60):
        files = code[start:start + 60]
        info = subprocess.check_output(["/usr/bin/otool", "-arch", "arm64", "-l", *files], text=True)
        versions = re.findall(
            r"cmd LC_(?:BUILD_VERSION|VERSION_MIN_MACOSX)\n\s*cmdsize \d+\n"
            r"(?:\s*platform \S+\n)?\s*(?:minos|version) (\d+\.\d+)", info
        )
        assert len(versions) == len(files), "Missing arm64 deployment target"
        assert all(tuple(map(int, v.split("."))) <= (14, 0) for v in versions), set(versions)
        for match in re.finditer(r"cmd (LC_\w+)\n\s*cmdsize \d+\n\s*(?:name|path) (.*?) \(offset", info):
            command, name = match.groups()
            if command == "LC_RPATH":
                assert name in (
                    "@executable_path/../Frameworks", "@executable_path/../lib",
                    "@loader_path/../..", "/usr/lib/swift",
                ), name
            elif command.endswith("_DYLIB") and command != "LC_ID_DYLIB":
                if name.startswith(("/System/Library/", "/usr/lib/")):
                    continue
                assert name in ("@rpath/libvlc.dylib", "@rpath/libvlccore.dylib"), name
                assert (frameworks / Path(name).name).is_file(), name
    for path in code:
        subprocess.run(["/usr/bin/codesign", "--verify", "--strict", path], check=True)
    print(f"arm64, deployment targets, dependencies and signatures verified for {len(code)} binaries")


def check_sources(root):
    src = Path(__file__).resolve().parents[1] / "src"
    for path in src.iterdir():
        if path.suffix in (".swift", ".h", ".py", ".txt"):
            assert filecmp.cmp(path, root / path.name, shallow=False), path
    for path in (src / "realurl").rglob("*"):
        if path.is_file() and (path.suffix == ".py" or path.name == "LICENSE"):
            assert filecmp.cmp(path, root / path.relative_to(src), shallow=False), path
    assert (root / "AppIcon.icns").stat().st_size > 0
    assert (root / "include/vlc/vlc.h").is_file()


def check_python(root):
    vendor = root / "vendor"
    assert Path(sys.executable).resolve() == root / "python/bin/python3.14"
    assert sys.version_info[:3] == (3, 14, 6) and sys.flags.isolated and sys.flags.no_site
    assert sys.dont_write_bytecode and Path(sys.prefix).resolve() == root / "python"
    assert not (vendor / "bin").exists() and not (root / "python/lib/python3.14/site-packages").exists()
    assert (root / "python/lib/python3.14/LICENSE.txt").is_file()
    assert (root / "licenses/python/LICENSE.openssl-3.txt").is_file()
    assert (root / "licenses/vlc/COPYING.LIB").is_file()
    expected = (root / "requirements.txt").read_text().splitlines()
    actual = [f"{dist.name}=={dist.version}" for dist in metadata.distributions(path=[str(vendor)])]
    assert sorted(map(str.lower, actual)) == sorted(map(str.lower, expected)), actual
    assert len((root / "runtime-lock.txt").read_text().splitlines()) == len(expected) + 4
    os.environ.pop("SSL_CERT_FILE", None)
    sys.path.insert(0, str(root))
    import bridge
    import auth_live
    import chat_live
    import live_status
    import certifi
    import lxml.etree
    import requests
    import streamlink
    from Crypto.Cipher import AES

    for module in (bridge, auth_live, chat_live, live_status, certifi, lxml.etree, requests, streamlink, AES):
        assert Path(module.__file__).resolve().is_relative_to(root), module
    assert all(Path(p).resolve().is_relative_to(root) for p in sys.path), sys.path
    assert Path(os.environ["SSL_CERT_FILE"]) == Path(certifi.where()) == vendor / "certifi/cacert.pem"
    assert ssl.create_default_context().get_ca_certs()
    print(f"Bundled Python {sys.version.split()[0]}, {len(actual)} packages, native imports and CA bundle passed")


def check_workers(root):
    def worker(script, arguments, value):
        result = subprocess.run(
            [sys.executable, "-I", "-B", "-S", "-u", root / script, *arguments],
            cwd=root, input=value, capture_output=True, text=True, check=True, timeout=20,
            env={"PATH": "/usr/bin:/bin:/usr/sbin:/sbin", "PYTHONHOME": "/nonexistent",
                 "PYTHONPATH": "/nonexistent", "LC_ALL": "C"},
        )
        return json.loads(result.stdout)

    assert worker("bridge.py", ["dy", "."], "!\n")["kind"] == "invalid"
    assert worker("auth_live.py", ["unsupported"], "")["kind"] == "error"
    assert worker("live_status.py", ["--with-author"], '["!"]') == ["!", "unknown", ""]
    print("Isolated playback, login and favorites worker protocols passed")


if __name__ == "__main__":
    assert __debug__ and sys.argv[2] in ("qa", "release")
    contents = Path(sys.argv[1]).resolve() / "Contents"
    info = plistlib.loads((contents / "Info.plist").read_bytes())
    expected_id = "local.sakura.livenook" + (".testrooms" if sys.argv[2] == "qa" else "")
    assert info["CFBundleIdentifier"] == expected_id
    assert info["LSMinimumSystemVersion"] == "14.0"
    check_code(contents, info["CFBundleExecutable"])
    check_sources(contents / "Resources")
    check_python(contents / "Resources")
    check_workers(contents / "Resources")
