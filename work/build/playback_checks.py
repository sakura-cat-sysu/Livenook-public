"""Offline regressions run with the packaged Python and workers on both platforms."""

import io
import json
import subprocess
import sys
import tempfile
import threading
import time
import zlib
from pathlib import Path
from unittest.mock import Mock, patch

# On Windows python314._pth already lists the packaged workers and vendor.
if sys.platform == "darwin":
    sys.path.insert(0, str(Path(sys.executable).resolve().parents[2]))

import bridge
import chat_live
import extra_live
import media_io
import stream_routes
import streamlink
import timeshift
from quality import RoomInfo


def check_packaged_sources():
    src = Path(__file__).resolve().parents[1] / "src"
    runtime = Path(sys.executable).resolve()
    app = runtime.parent / "app" if media_io.IS_WINDOWS else runtime.parents[2]
    assert Path(bridge.__file__).resolve().parent == app
    scripts = sorted(src.glob("*.py")) + sorted((src / "realurl").rglob("*.py"))
    for source in scripts:
        relative = source.relative_to(src)
        assert (app / relative).read_bytes() == source.read_bytes(), relative
    print(f"Packaged workers match all {len(scripts)} Python sources")


def _sample_flv_tag(t, key=False, conf=False):
    body = bytes([0x17 if key else 0x27, 0 if conf else 1]) + b"x" * 40
    return timeshift.stamp(
        bytes([9]) + len(body).to_bytes(3, "big") + bytes(7) + body + (len(body) + 11).to_bytes(4, "big"),
        t,
    )


def check_cache_and_short_write():
    head = _sample_flv_tag(0, True, True)
    src = timeshift.HEADER + head + b"".join(_sample_flv_tag(i * 100, i % 5 == 0) for i in range(40))
    with tempfile.TemporaryDirectory() as tmpdir:
        c = timeshift.Cache(limit=1200, window=1500, media_dir=tmpdir)
        try:
            for frame, init in timeshift.packets(src[:17], io.BytesIO(src[17:])):
                c.append(frame, init, 1)
            with c.cv:
                k = c.key(0)
                assert c.latest == 3900 and c.end - k.pos <= 1200 and c.latest - k.ms <= 1500
                pos, t, data, _ = c.batch(k.pos, 1, k.ms)
                assert pos == c.end and t == 3900 and data[11] == 0x17 and timeshift.timestamp(data) == 0
                c.append(_sample_flv_tag(9000, True), k.init, 2)
                assert c.batch(pos, 1, k.ms)[-1].source == 2
        finally:
            c.file.close()

        # Short wraparound write via storage interface invalidates only overwritten keyframe.
        t0 = _sample_flv_tag(0, True)
        t1 = _sample_flv_tag(500, True)
        ring = timeshift.Cache(limit=2 * len(t0) + 4, media_dir=tmpdir)
        try:
            ring.append(t0, timeshift.HEADER, 1)
            ring.append(t1, timeshift.HEADER, 1)
            ring.finished = True
            real_write = media_io.write_at

            def short_wrap(storage, data, offset):
                return real_write(storage, data if offset else data[:1], offset)

            with patch.object(media_io, "write_at", short_wrap):
                try:
                    ring.append(t0, timeshift.HEADER, 2)
                except OSError:
                    pass
                else:
                    raise AssertionError("short write accepted")
            assert ring.finished and ring.source == 1 and ring.latest == 500
            assert len(ring.keys) == 1 and ring.read(ring.key(-1).pos, len(t1)) == t1
        finally:
            ring.file.close()
    print("2. Cache ring wraparound, source boundary, and storage-level short-write check ok")


def check_bili_codecs_and_bomb_cap():
    assert chat_live.has_brotli(), "Expected Brotli support in the packaged runtime"
    dm_body = json.dumps({"cmd": "DANMU_MSG", "info": [[0] * 16, "测试弹幕", [0, "晴空"]]}).encode("utf-8")
    inner = chat_live.bili_pack(dm_body, 5, 0)

    # Both zlib (ver=2) and Brotli (ver=3) decode identically.
    for ver, comp in ((2, zlib.compress(inner)), (3, chat_live.brotli_compress(inner))):
        unpacked = chat_live.bili_unpack_packets(chat_live.bili_pack(comp, 5, ver))
        assert len(unpacked) == 1
        msgs, _ = chat_live.bili_decode_event(unpacked[0][1])
        assert msgs == [("晴空", "测试弹幕")], (ver, msgs)

    # 8 MiB decompression bomb rejection for BOTH zlib and Brotli.
    oversized = b"A" * (chat_live.MAX_DECOMPRESSED_BYTES + 65536)
    z_bomb = zlib.compress(oversized)
    br_bomb = chat_live.brotli_compress(oversized)
    for label, fn, payload in (
        ("zlib", lambda d: chat_live._decompress_bounded(d, zlib.MAX_WBITS, "zlib"), z_bomb),
        ("brotli", chat_live.brotli_decompress, br_bomb),
    ):
        try:
            fn(payload)
        except ValueError as err:
            assert "cap" in str(err)
        else:
            raise AssertionError(f"{label} bomb exceeded cap without raising ValueError")

    # Fallback capability when Brotli is unavailable selects protover=2.
    with patch.object(chat_live, "_PYTHON_BROTLI", None), patch.object(chat_live, "_LIBCOMPRESSION", None):
        assert not chat_live.has_brotli()
    print("4. Bilibili zlib + Brotli codecs, 8 MiB bomb cap, and zlib fallback ok")


def check_three_isolated_entrypoints():
    py = sys.executable
    app_dir = Path(bridge.__file__).resolve().parent
    flags = [py, "-I", "-B", "-S", "-u", "-X", "utf8"]

    # 1) bridge.py invalid input emits clean invalid JSON event and exits 0.
    with tempfile.TemporaryDirectory() as tmpdir:
        r1 = subprocess.run(
            [*flags, str(app_dir / "bridge.py"), "dy", tmpdir],
            input="https://example.invalid/not-supported\n",
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=10,
            check=False,
        )
        assert r1.returncode == 0, r1.stderr
        ev1 = json.loads(r1.stdout.strip().splitlines()[0])
        assert ev1["kind"] == "invalid"

    # 2) live_status.py empty list exits cleanly with 0.
    r2 = subprocess.run(
        [*flags, str(app_dir / "live_status.py")],
        input="[]",
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=10,
        check=False,
    )
    assert r2.returncode == 0 and r2.stdout.strip() == "", (r2.returncode, r2.stderr)

    # 3) auth_live.py unsupported site emits error JSON event and exits 0.
    r3 = subprocess.run(
        [*flags, str(app_dir / "auth_live.py"), "dy"],
        input="",
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=10,
        check=False,
    )
    assert r3.returncode == 0, r3.stderr
    ev3 = json.loads(r3.stdout.strip().splitlines()[0])
    assert ev3["kind"] == "error"
    print("5. Three isolated entrypoints (bridge.py, live_status.py, auth_live.py) ok")


def check_route_selection():
    from streamlink.stream.http import HTTPStream

    session = streamlink.Streamlink(plugins_builtin=False)
    slow = HTTPStream(session, "https://slow.invalid/test")
    fast = HTTPStream(session, "https://fast.invalid/test")
    release = threading.Event()
    closed = threading.Event()
    calls = []

    def probe(candidate):
        stream = candidate.stream
        calls.append(stream)
        fd = io.BytesIO()
        if stream is slow:
            release.wait(2)
            fd = Mock(close=closed.set)
        return fd, None, b"first", None

    routes = stream_routes.Routes()
    attempt = stream_routes.Attempt(routes, lambda: True, probe)
    attempt.HEDGE = 0.01
    result = attempt.pick("hd", [slow, fast])
    assert calls == [slow, fast] and result and attempt.host == "fast.invalid"
    result[0].close()
    release.set()
    assert closed.wait(1), "late stream was not closed"

    calls.clear()
    release.clear()
    closed.clear()
    routes.avoid = "slow.invalid"
    attempt = stream_routes.Attempt(routes, lambda: True, probe)
    attempt.pick("hd", [slow, fast])[0].close()
    assert calls == [fast], "healthy primary opened an unnecessary backup"
    attempt.TIMEOUT = 0.1
    assert attempt.pick("low", [slow]) is None
    release.set()
    assert closed.wait(1)
    assert isinstance(attempt.error, TimeoutError)
    profile = dict(width=1920, height=1080, fps=60, vcodec="avc")
    variants = {slow: dict(profile, bitrate=6000), fast: dict(profile, bitrate=4500)}
    assert stream_routes.economical([slow, fast], variants) == [fast, slow]
    for field, value in [("fps", 30), ("height", 720), ("vcodec", "hevc"), ("bitrate", 0)]:
        variants[fast] = dict(profile, bitrate=4500)
        variants[fast][field] = value
        assert stream_routes.economical([slow, fast], variants) == [slow, fast]
    # Exercise the actual candidate wrapper, including interruption inside read().
    interrupted = threading.Event()
    blocked = Mock()
    blocked.read.side_effect = lambda size: interrupted.wait(2) and b""
    blocked.close.side_effect = interrupted.set
    stream = Mock(url="https://blocked.invalid/live")
    stream.open.return_value = blocked
    attempt = stream_routes.Attempt(routes, lambda: True, bridge.first_key)
    attempt.TIMEOUT = 0.15
    assert attempt.pick("hd", [stream]) is None and interrupted.wait(1)
    blocked.close.assert_called_once()
    print("6. Delayed alternate, timeout, loser disposal and compatible bitrate ordering ok")


def check_fast_menu():
    session = streamlink.Streamlink(plugins_builtin=False)
    calls = []

    def bili_get(url, params=None, **kwargs):
        qn = int(params["qn"])
        calls.append(qn)
        codec = dict(
            codec_name="avc", current_qn=qn, accept_qn=[10000, 400, 250],
            base_url=f"/{qn}.flv", url_info=[dict(host="https://live.invalid", extra="")],
        )
        playurl = {"stream": [{"format": [{"format_name": "flv", "codec": [codec]}]}]}
        return Mock(**{"json.return_value": {"data": {"playurl_info": {"playurl": playurl}}}})

    def try_open(stream):
        return io.BytesIO(), None, b"first", None

    attempt = stream_routes.Attempt(stream_routes.Routes(), lambda: True, try_open)
    with (
        patch.object(session.http, "get", side_effect=bili_get),
        patch.object(extra_live, "_bili_room_metadata", return_value={}),
        patch.object(streamlink, "Streamlink", return_value=session),
        patch.object(bridge, "send"),
    ):
        key, options, result = bridge.resolve("bili", "1", "test", "", "", attempt=attempt)
        assert key == "10000" and len(options) == 1 and calls == [10000]
        assert list(attempt.finish()) == ["10000", "400", "250"]
        assert calls == [10000, 400, 250]
        result[0].close()

    def post(url, data, **kwargs):
        rate = int(data["rate"])
        calls.append(rate)
        response = dict(rate=rate, rtmp_live=f"https://live.invalid/{rate}.flv",
                        multirates=[dict(rate=0), dict(rate=4)])
        return Mock(**{"json.return_value": dict(error=0, data=response)})

    calls.clear()
    enc = Mock(headers={}, **{"json.return_value": dict(error=0, data=dict(enc_data="test"))})
    attempt = stream_routes.Attempt(stream_routes.Routes(), lambda: True, try_open)
    with (
        patch.object(session.http, "get", return_value=enc),
        patch.object(session.http, "post", side_effect=post),
        patch.object(extra_live, "douyu_auth", return_value="test"),
    ):
        groups = extra_live.douyu_groups(session, "1", RoomInfo("douyu"), "4", attempt=attempt)
        assert list(groups) == ["4"] and calls == [4]
        assert list(attempt.finish()) == ["0", "4"] and calls == [4, 0]
        attempt.ready[1][0].close()
    with patch.object(bridge, "Player"), patch.object(bridge, "send"):
        room = bridge.Room("bili", "1", "test", "", "")
        with room.dvr.file:
            room.quality = "hd"
            room.menu = [["hd", "原有"]]
            old = room._attempt()
            old.info = RoomInfo("bili")
            old.finish = lambda: {"hd": [], "low": []}
            with patch.object(room.routes, "schedule_menu") as schedule:
                room._finish_menu(old)
                room._attempt()
                schedule.call_args.args[0]()
                assert room.menu == [["hd", "原有"]]
                latest = room._attempt()
                latest.info, latest.finish = old.info, old.finish
                room._finish_menu(latest)
                schedule.call_args.args[0]()
                assert [key for key, _ in room.menu] == ["hd", "low"]
    print("7. Bilibili and Douyu early playback and stale menu rejection ok")


def check_batch():
    tags = [_sample_flv_tag(i * 40, i % 25 == 0) for i in range(100)]
    body = timeshift.HEADER + b"".join(tags)
    stream = Mock()
    stream.open.return_value = io.BytesIO(body)
    fd, groups, head, init = bridge.first_key(stream, grouped=True)
    cache = timeshift.Cache(limit=len(body) + 30)
    with cache.file, fd:
        with (
            patch.object(media_io, "write_at", wraps=media_io.write_at) as writes,
            patch.object(media_io, "read_at", wraps=media_io.read_at) as reads,
        ):
            cache.append(head, init, 1)
            for group in groups:
                cache.append_batch(group, 1)
            end, _, data, _ = cache.batch(0, 1, 0)
            assert end == cache.end and bytes(data) == b"".join(tags)
            assert writes.call_count == 2 and reads.call_count == 1
        cache.append_batch([(tag, init if i % 25 == 0 else None) for i, tag in enumerate(tags)], 1)
        key = cache.key(-1)
        end, _, data, _ = cache.batch(key.pos, 1, key.ms)
        assert end == cache.end and timeshift.timestamp(data) == 0

    cache = timeshift.Cache()
    with cache.file:
        size = 180000
        big = bytes([9]) + size.to_bytes(3, "big") + bytes(7 + size + 4)
        cache.append(head, init, 1)
        cache.append_batch([(big, None), (head, init)], 1)
        pos, _, data, _ = cache.batch(0, 1, 0)
        assert bytes(data) == head
        pos, _, data, _ = cache.batch(pos, 1, 0)
        assert bytes(data) == big
        assert cache.batch(pos, 1, 0)[0] == cache.end
    print("8. 100 FLV tags in two writes and one read, wraparound and oversized block ok")


def check_recovery():
    head = _sample_flv_tag(0, True)
    with patch.object(bridge, "Player"), patch.object(bridge, "send"):
        room = bridge.Room("hy", "1", "test", "", "")
        room.RECONNECT_BACKOFFS = (0, 0)
        room.serial = 1
        with room.dvr.file:
            first = (io.BytesIO(), iter([[(head, None)]]), head, timeshift.HEADER)
            with (
                patch.object(room, "_resolve_once", return_value=("hd", [["hd", "高清"]], first)) as lookup,
                patch.object(media_io, "write_at", side_effect=[len(head), OSError("full")]),
            ):
                room.open(1, "quality", "hd")
                assert lookup.call_count == 1 and room.dvr.finished and room.dvr.end == len(head)
            room.current_stream = first[0]
            room.last_progress = time.monotonic() - 20
            with patch.object(bridge, "close_async") as close:
                room.raw = True
                room.check_stream_progress()
                close.assert_not_called()
                room.raw = False
                room.check_stream_progress()
                room.check_stream_progress()
                close.assert_called_once_with(first[0])
            room.current_stream = first[0]
            room.player.pipe.name = "a" * 24
            room.player.matches_pipe.side_effect = lambda value: value == room.player.pipe.name
            room.dvr.finished = False
            with patch.object(room, "request") as request:
                room.command(dict(op="refresh", value="media:" + "b" * 24))
                request.assert_not_called()
                room.command(dict(op="refresh", value="media:" + room.player.pipe.name))
                request.assert_called_once_with("recover", "hd")

            def handoff(fd, first, ended):
                fd.close()
                ended.set()

            room.player.passthrough.side_effect = handoff
            raw = [("hd", [["hd", "高清"]], (io.BytesIO(), None, b"ts", None)) for _ in range(3)]
            with patch.object(room, "_resolve_once", side_effect=raw) as lookup:
                room.serial = 2
                room.open(2, "quality", "hd")
                assert lookup.call_count == 3
                assert all(c.args[:2] == ("hd", True) for c in lookup.call_args_list)
                assert all(result[2][0].closed for result in raw)
    print("9. Disk failure isolation, stale pipe rejection and bounded direct-stream retries ok")


def run():
    check_packaged_sources()
    check_cache_and_short_write()
    check_bili_codecs_and_bomb_cap()
    check_three_isolated_entrypoints()
    check_route_selection()
    check_fast_menu()
    check_batch()
    check_recovery()
    print("Shared packaged playback checks passed.")


if __name__ == "__main__":
    run()
