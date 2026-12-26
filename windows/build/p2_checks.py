"""Fast P2 isolated-runtime regression checks for Windows embedded CPython 3.14."""

import io
import os
import sys
import tempfile
import threading
import time
from pathlib import Path

import brotli
import certifi
import cffi
import lxml
import streamlink
import trio
import win32file
import win32pipe
from Crypto.Cipher import AES

import auth_live
import bridge
import chat_live
import extra_live
import live_status
import media_io
import timeshift

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "work/build"))
import playback_checks
from playback_checks import _sample_flv_tag


def check_dependencies_and_certs():
    vendor_bin = Path(sys.executable).resolve().parent / "vendor" / "bin"
    launchers = sorted(p.name for p in vendor_bin.glob("*.exe"))
    assert not launchers, f"Unexpected pip launchers in vendor/bin: {launchers}"
    assert os.path.isfile(certifi.where()), "certifi cacert.pem missing"
    assert os.path.isfile(os.environ.get("SSL_CERT_FILE", "")), "SSL_CERT_FILE not pointing to cacert.pem"
    from streamlink.plugins.douyin import Douyin  # noqa: F401
    from streamlink.plugins.huya import Huya  # noqa: F401
    import realurl.huya  # noqa: F401
    import realurl.huya_video  # noqa: F401
    assert cffi.__version__ and lxml.__version__ and trio.__version__ and brotli.__version__
    assert AES and streamlink.__version__ == "8.6.3"
    print("1. Isolated imports, certifi, streamlink plugins, realurl, pywin32, cffi, brotli ok")


def check_windows_named_pipe_player():
    head = _sample_flv_tag(0, True, True)
    seg = timeshift.HEADER + head + b"".join(_sample_flv_tag(i * 100, i % 5 == 0) for i in range(15))
    events = []
    received_chunks = []
    reader_errors = []

    def read_pipe_async(pipe_hex):
        path = rf"\\.\pipe\Livenook-{pipe_hex}"
        try:
            h = win32file.CreateFile(
                path,
                win32file.GENERIC_READ,
                0,
                None,
                win32file.OPEN_EXISTING,
                0,
                None,
            )
            try:
                buf = bytearray()
                while True:
                    try:
                        _, chunk = win32file.ReadFile(h, 16384)
                        if not chunk:
                            break
                        buf.extend(chunk)
                    except Exception:
                        break
                received_chunks.append(bytes(buf))
            finally:
                win32file.CloseHandle(h)
        except Exception as exc:
            reader_errors.append(exc)

    def fake_send(kind, **fields):
        events.append((kind, fields))
        if kind == "media":
            threading.Thread(target=read_pipe_async, args=(fields["name"],), daemon=True).start()

    with tempfile.TemporaryDirectory() as tmpdir:
        shutdown = threading.Event()
        cache = timeshift.Cache(media_dir=tmpdir)
        player = timeshift.Player(tmpdir, cache, shutdown, fake_send)
        try:
            for frame, init in timeshift.packets(seg[:17], io.BytesIO(seg[17:])):
                cache.append(frame, init, 1)
            with cache.cv:
                cache.finished = True
                cache.cv.notify_all()
            player.seek(-1)
            deadline = time.monotonic() + 5.0
            while len(received_chunks) < 1 and time.monotonic() < deadline:
                time.sleep(0.02)
            assert not reader_errors, reader_errors
            assert len(received_chunks) == 1 and received_chunks[0].startswith(b"FLV"), len(received_chunks)

            # Passthrough path over Windows Named Pipe
            direct_stream = io.BytesIO(b"body-ts-payload")
            player.passthrough(direct_stream, b"G" + b"\x00" * 187 + b"G")
            deadline = time.monotonic() + 5.0
            while len(received_chunks) < 2 and time.monotonic() < deadline:
                time.sleep(0.02)
            assert not reader_errors, reader_errors
            assert len(received_chunks) == 2
            assert received_chunks[1].startswith(b"G") and received_chunks[1].endswith(b"body-ts-payload")
        finally:
            shutdown.set()
            with cache.cv:
                cache.cv.notify_all()
            player.thread.join(timeout=3)
            assert not player.thread.is_alive()
            cache.file.close()
    print("3. Windows Named Pipe Player (FLV DVR + direct passthrough) ok")


if __name__ == "__main__":
    check_dependencies_and_certs()
    check_windows_named_pipe_player()
    playback_checks.run()
    print("ALL P2 ISOLATED PYTHON CHECKS PASSED.")
