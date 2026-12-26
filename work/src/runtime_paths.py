"""Dependency paths for isolated Python workers on macOS and Windows."""

import os
import sys
from pathlib import Path


def configure_runtime(root: Path) -> None:
    # macOS places vendor next to the scripts. Windows adds its sibling via python314._pth.
    vendor = root / "vendor"
    if vendor.is_dir() and str(vendor) not in sys.path:
        sys.path.insert(1, str(vendor))
    for directory in (vendor, root.parent / "vendor"):
        bundle = directory / "certifi" / "cacert.pem"
        if bundle.is_file():
            os.environ.setdefault("SSL_CERT_FILE", str(bundle))
            break
