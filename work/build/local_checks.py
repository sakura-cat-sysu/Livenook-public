from pathlib import Path
from threading import Event
from unittest.mock import Mock, patch
import sys, io, time, os, tempfile

sys.path.insert(0, str(Path("work/src").resolve()))
sys.path.insert(1, str(Path(sys.executable).resolve().parents[2] / "vendor"))
from timeshift import Cache, HEADER, packets, stamp, timestamp
from selectors_live import choices
from streamlink import Streamlink
from streamlink.plugins.huya import Huya
from streamlink.plugins.douyin import Douyin
from streamlink.stream.http import HTTPStream


def sample(t, key=False, conf=False):
    b = bytes([0x17 if key else 0x27, 0 if conf else 1]) + b"x" * 50
    return stamp(
        bytes([9]) + len(b).to_bytes(3, "big") + bytes(7) + b + (len(b) + 11).to_bytes(4, "big"), t
    )


src = HEADER + sample(0, True, True) + b"".join(sample(i * 100, i % 5 == 0) for i in range(60))
for limit, period in ((1000, 2000), (100000, 1000), (100000, 10000)):
    c = Cache(limit, period)
    for frame, init in packets(src[:17], io.BytesIO(src[17:])):
        c.append(frame, init, 1)
    with c.cv:
        k = c.key(0)
        assert c.latest == 5900 and c.end - k.pos <= limit and c.latest - k.ms <= period
        pos, t, data, s = c.batch(k.pos, 1, k.ms)
        assert pos == c.end and t == 5900 and data[11] == 0x17 and timestamp(data) == 0
        assert c.key(-1).ms == 5500
        assert c.key(5290).ms == 5000
        c.append(sample(12000, True), k.init, 2)
        assert c.batch(pos, 1, k.ms)[-1].source == 2
        assert c.latest == 5940
    c.file.close()
print("FLV parsing, seek, byte/time limits and source boundary ok")
session = Streamlink({"http-timeout": 10, "stream-timeout": 12}, plugins_builtin=False)
for plugin, host, names in [
    (Huya, "www.huya.com", ["al_source", "ab_source", "al_4000k", "ab_2000k"]),
    (Douyin, "live.douyin.com", ["full_hd1", "hd1", "sd1"]),
]:
    p = plugin(session, "https://" + host + "/123")

    def provide():
        for name in names:
            if plugin == Huya:
                p.QUALITY_WEIGHTS[name] = 10000 if name.endswith("source") else int(name[3:-1])
            yield name, HTTPStream(session, "https://example.invalid/fake.flv")

    p._get_streams = provide
    m = choices("hy" if plugin == Huya else "dy", p.streams())
    print("local representations", list(m))
    assert len(m) == 3
import bridge

logs = []
pipes = []
directory = tempfile.TemporaryDirectory()


def collect(kind, **obj):
    # Act like AppKit: open and unlink the FIFO before the producer writes.
    if kind == "media":
        path = Path(directory.name) / obj["name"]
        pipes.append(os.open(path, os.O_RDONLY | os.O_NONBLOCK))
        path.unlink()
    logs.append((kind, obj))


bridge.send = collect


def fake_resolve(site, rid, url, legacy, wanted, strict, listing, **kwargs):
    if fake_resolve.fail:
        raise ValueError()
    stream = Mock()
    stream.open.return_value = io.BytesIO(src)
    return wanted or "source", [["source", "原画"], ["4000k", "高清"]], kwargs["attempt"].probe(stream)


fake_resolve.fail = False
bridge.resolve = fake_resolve
room = bridge.Room("hy", "123", "", "", directory.name)


def waitfor(pred):
    for _ in range(500):
        if pred():
            return
        time.sleep(0.02)
    raise RuntimeError(str(logs[-4:]))


try:
    room.request("start")
    waitfor(lambda: room.dvr.finished and room.player.state == "end")
    assert room.active == 1 and room.dvr.latest == 5900
    assert os.read(pipes[0], 3) == b"FLV"
    room.command({"op": "quality", "value": "4000k"})
    waitfor(lambda: room.active == 2 and room.dvr.finished)
    assert room.quality == "4000k"
    old = room.dvr.latest
    fake_resolve.fail = True
    for op in ("refresh", "quality"):
        room.command({"op": op, "value": "source"})
        waitfor(lambda: not room.busy)
        assert room.active == 2 and room.dvr.latest == old and room.quality == "4000k"
    fake_resolve.fail = False
    room.command({"op": "refresh"})
    waitfor(lambda: room.active == 5 and room.dvr.finished)
    assert room.dvr.latest > old and room.quality == "4000k" and room.dvr.key(0).ms == 0
    room.command({"op": "seek", "value": "1000"})
    waitfor(lambda: room.player.position == 1000)
    archive = [obj for kind, obj in logs if kind == "media"][-1]
    assert archive["archive"] == "1" and not room.player.matches_pipe(archive["name"])
    room.command({"op": "seek", "value": "-1"})
    waitfor(lambda: room.player.position > old)
    room.command({"op": "quality", "value": []})
    assert room.serial == 5
    pending = io.BytesIO()
    with room.dvr.cv:
        room.player.passthrough(pending, b"old")
        room.player.seek(1000)
    waitfor(lambda: pending.closed)
    latest = io.BytesIO(b"body")
    room.player.passthrough(latest, b"head")
    waitfor(lambda: latest.closed)
    assert os.read(pipes[-1], 8) == b"headbody"
    assert [obj["archive"] for kind, obj in logs if kind == "media"][-1] == "0"
    print("FIFO playback, switching, failure recovery, seek, live return and direct playback passed")
finally:
    bridge.shutdown.set()
    room.player.thread.join(4)
    assert not room.player.thread.is_alive()
    for fd in pipes:
        os.close(fd)
    room.dvr.file.close()
    directory.cleanup()


def check_fifo_recovery():
    """Exercise a stalled network reader and direct EOF against real, unlinked macOS FIFOs."""
    calls, inputs, streams = [], [], []
    chat = bridge.chat_version

    def receive(kind, **fields):
        if kind == "media":
            name = fields["name"]
            path = Path(tmp) / name
            fd = os.open(path, os.O_RDONLY | os.O_NONBLOCK)
            path.unlink()
            inputs.append((name, fd))

    def lookup(site, rid, url, legacy, wanted, strict, listing, **kwargs):
        calls.append((wanted, strict))
        stream = Mock()
        if len(calls) == 3:
            stream.open.return_value = io.BytesIO((b"G" + bytes(187)) * 2)
        else:
            released = Event()
            body = io.BytesIO(src)

            def read(size):
                data = body.read(size)
                if not data:
                    released.wait(10)
                return data

            stream.open.return_value = Mock(read=read, close=released.set)
            streams.append(released)
        return "hd", [["hd", "高清"]], kwargs["attempt"].probe(stream)

    bridge.shutdown.clear()
    with (
        tempfile.TemporaryDirectory() as tmp,
        patch.object(bridge, "send", side_effect=receive),
        patch.object(bridge, "resolve", side_effect=lookup),
    ):
        live = bridge.Room("hy", "1", "test", "", tmp)
        live.RECONNECT_BACKOFFS = (0, 0)
        try:
            live.request("quality", "hd")
            waitfor(lambda: len(inputs) == 1 and live.dvr.latest == 5900)
            live.command({"op": "seek", "value": "-1"})
            waitfor(lambda: len(inputs) == 2)
            live.command({"op": "refresh", "value": "media:" + inputs[0][0]})
            assert live.serial == 1 and live.player.matches_pipe(inputs[1][0])
            live.command({"op": "refresh", "value": "media:" + inputs[1][0]})
            waitfor(lambda: len(inputs) == 3 and streams[0].is_set() and live.dvr.latest == 11840)
            assert live.serial == 2 and live.dvr_source == 2 and not live.busy
            with live.guard:
                live.last_progress = time.monotonic() - 19
            live.check_stream_progress()
            waitfor(lambda: len(inputs) == 5 and live.dvr_source == 3 and not live.raw)
            assert streams[1].is_set() and calls == [("hd", True)] * 4
            assert live.player.matches_pipe(inputs[-1][0]) and bridge.chat_version == chat
            assert os.read(inputs[3][1], 376) == (b"G" + bytes(187)) * 2
            assert live.dvr.key(0).ms == 0 and live.dvr.latest > 11840
            live.auto_reconnect = False
            streams[-1].set()
            waitfor(lambda: live.dvr.finished)
            print("FIFO live reopen, pipe-scoped recovery, network timeout and FLV/TS/FLV reconnect passed")
        finally:
            bridge.shutdown.set()
            for released in streams:
                released.set()
            live.player.thread.join(4)
            assert not live.player.thread.is_alive()
            for _, fd in inputs:
                os.close(fd)
            live.dvr.file.close()
            assert not list(Path(tmp).iterdir())


check_fifo_recovery()
