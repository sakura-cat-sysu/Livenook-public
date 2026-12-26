"""Feed identical synthetic media through packaged FIFO/named pipe writers and native probes."""

import argparse
import hashlib
import json
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FIXTURES = ROOT / "windows/Tests/Fixtures/media"
if sys.platform == "darwin":
    sys.path.insert(0, str(Path(sys.executable).resolve().parents[2]))

import media_io


def measure(probe, mode, body, pause_ms):
    with tempfile.TemporaryDirectory() as working:
        pipe = media_io.create_media_pipe(working)
        stopped = threading.Event()
        args = [probe, pipe.name] if media_io.IS_WINDOWS else [
            probe, pipe.fifo, Path(media_io.__file__).parents[1] / "Frameworks/plugins", mode
        ]
        try:
            process = subprocess.Popen(args, stdout=subprocess.PIPE, text=True)
            watchdog = threading.Timer(30, process.kill)
            watchdog.start()
            try:
                pipe.wait_connected(stopped, lambda: process.poll() is not None)
                assert process.stdout.readline().strip() == "READY", "Decoder startup failed"
                start = time.monotonic()
                for index in range(120):
                    target = start + index * 0.05 + (pause_ms / 1000 if index >= 55 else 0)
                    time.sleep(max(0, target - time.monotonic()))
                    chunk = body[len(body) * index // 120 : len(body) * (index + 1) // 120]
                    pipe.write(chunk, stopped, lambda: False)
                pipe.close()
                output, _ = process.communicate(timeout=15)
                assert process.returncode == 0, (process.returncode, output)
            finally:
                watchdog.cancel()
                if process.poll() is None:
                    process.kill()
                process.wait()
        finally:
            pipe.close()
    result = json.loads(output)
    assert result["width"] == 640 and result["height"] == 360, result
    assert result["first_ms"] > 0 and result["frames"] >= 20 and result["clock_ms"] >= 4000, result
    if mode == "adaptive":
        assert result["observed_bytes"] == len(body), result
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("probe", type=Path)
    parser.add_argument("--rounds", type=int, choices=range(1, 11), default=1)
    args = parser.parse_args()
    modes = ["adaptive"] if media_io.IS_WINDOWS else ["direct", "adaptive"]
    checksums = (FIXTURES / "SHA256SUMS.txt").read_text().splitlines()
    assert len(checksums) == 2
    for iteration in range(1, args.rounds + 1):
        for line in checksums:
            sha, name = line.split()
            body = (FIXTURES / name).read_bytes()
            assert hashlib.sha256(body).hexdigest() == sha, name
            for pause in (0, 1200):
                for mode in modes:
                    row = dict(platform=sys.platform, mode=mode, trial=iteration, format=name.split(".")[-1],
                               pause_ms=pause, sent_bytes=len(body))
                    row.update(measure(args.probe.resolve(), mode, body, pause))
                    print("PLAYBACK " + json.dumps(row, sort_keys=True), flush=True)
        modes.reverse()


if __name__ == "__main__":
    main()
