"""A single-room, bounded, temporary cache for HTTP-FLV, with no local server."""

import threading
import time
from bisect import bisect_right
from collections import deque
from contextlib import suppress
from dataclasses import dataclass

import media_io

MAX_BYTES = 1_000_000_000
WINDOW_MS = 30 * 60 * 1000
HEADER = b"FLV\x01\x05\x00\x00\x00\x09\x00\x00\x00\x00"


def close_async(fd):
    """A network stream may block while closing. Never delay the next playback."""

    def close():
        with suppress(Exception):
            fd.close()

    threading.Thread(target=close, daemon=True).start()


def stamp(tag, ms):
    timebytes = (ms & 0xFFFFFFFF).to_bytes(4, "big")
    return tag[:4] + timebytes[1:] + timebytes[:1] + tag[8:]


def timestamp(tag):
    return int.from_bytes(tag[4:7], "big") + (tag[7] << 24)


def packets(first, fd, *, grouped=False):
    """Return complete tags, retaining full codec headers at random access points."""
    buf = bytearray(first)
    start = int.from_bytes(buf[5:9], "big") + 4
    if not 13 <= start <= 65540:
        raise ValueError("invalid FLV header")
    configs = {}
    pending = []
    started = False
    header = first[:5] + HEADER[5:]
    while True:
        while len(buf) >= start + 11:
            length = int.from_bytes(buf[start + 1 : start + 4], "big") + 15
            if length > 16 * 1024 * 1024:
                raise ValueError("oversized FLV tag")
            if len(buf) < start + length:
                break
            tag = bytes(buf[start : start + length])
            start += length
            if tag[0] not in (8, 9) or length < 17:
                continue
            kind, flags = tag[0], tag[11]
            is_video = kind == 9
            extended = is_video and flags & 0x80
            if extended:
                config = (flags & 15) == 0
            elif is_video:
                config = flags & 15 in (7, 12, 13) and tag[12] == 0
            else:
                config = flags >> 4 == 10 and tag[12] == 0
            if config:
                configs[kind] = stamp(tag, 0)
                continue
            keyframe = is_video and ((flags >> 4) & 7) == 1
            init = header + configs.get(9, b"") + configs.get(8, b"") if keyframe else None
            if not grouped:
                yield tag, init
            elif started:
                pending.append((tag, init))
            elif keyframe:
                started = True
                yield [(tag, init)]
        if pending:
            # Flush only tags already in hand, never wait for another network read.
            yield pending
            pending = []
        if start and len(buf) >= start:
            del buf[:start]
            start = 0
        data = fd.read(32768)
        if not data:
            return
        buf.extend(data)


@dataclass
class Key:
    pos: int
    ms: int
    init: bytes
    source: int


class Cache:
    """Positions are logical byte offsets. Files have no persistent pathname."""

    def __init__(self, limit=MAX_BYTES, window=WINDOW_MS, media_dir=""):
        self.storage = media_io.CacheStorage(media_dir)
        self.file = self.storage.file
        self.limit = limit
        self.window = window
        self.keys = deque()
        self.end = 0
        self.latest = 0
        self.raw = None
        self.source = 0
        self.cv = threading.Condition()
        self.finished = False

    def append(self, tag, init, source):
        with self.cv:
            if len(tag) > self.limit:
                raise ValueError("tag exceeds cache")
            if source != self.source and not init:
                return
            value = timestamp(tag)
            raw = self.raw if source == self.source else None
            if raw is None:
                delta = 40 if self.end else 0
            else:
                delta = value - raw
                if delta < -5000 or delta > 30000:
                    delta = 40
            latest = self.latest + max(0, delta)
            tag = stamp(tag, latest)
            written = self._write(tag)

            if source != self.source:
                self.source = source
                self.finished = False
            if delta >= 0:
                self.raw = value
            self.latest = latest
            if init:
                self.keys.append(Key(self.end, latest, init, source))
            while self.keys and latest - self.keys[0].ms > self.window:
                self.keys.popleft()
            self.end += written
            self.cv.notify_all()

    def _write(self, data):
        pos = self.end % self.limit
        left = min(self.limit - pos, len(data))
        written = 0
        try:
            written = media_io.write_at(self.storage, data[:left], pos)
            if written == left and left < len(data):
                written += media_io.write_at(self.storage, data[left:], 0)
            if written != len(data):
                raise OSError("short write")
            return written
        finally:
            # A partial write may already have overwritten the oldest bytes in the ring.
            while self.keys and self.end + written - self.keys[0].pos > self.limit:
                self.keys.popleft()

    def append_batch(self, tags, source):
        """Append one already parsed block from a validated FLV source."""
        with self.cv:
            if source != self.source or self.raw is None:
                raise ValueError("uncommitted source")
            if len(tags) == 1 or sum(len(tag) for tag, _ in tags) > self.limit:
                for tag, init in tags:
                    self.append(tag, init, source)
                return
            raw, latest = self.raw, self.latest
            data = bytearray()
            keys = []
            for tag, init in tags:
                value = timestamp(tag)
                delta = value - raw
                if delta < -5000 or delta > 30000:
                    delta = 40
                if delta >= 0:
                    latest += delta
                    raw = value
                if init:
                    keys.append(Key(self.end + len(data), latest, init, source))
                data.extend(stamp(tag, latest))
            written = self._write(data)
            self.raw, self.latest = raw, latest
            self.end += written
            self.keys.extend(keys)
            while self.keys and latest - self.keys[0].ms > self.window:
                self.keys.popleft()
            self.cv.notify_all()

    def read(self, pos, size):
        index = pos % self.limit
        left = min(size, self.limit - index)
        part = media_io.read_at(self.storage, left, index)
        if len(part) != left:
            raise OSError("incomplete read")
        if left < size:
            part += media_io.read_at(self.storage, size - left, 0)
        if len(part) != size:
            raise OSError("incomplete read")
        return part

    def key(self, ms):
        if ms < 0:
            return self.keys[-1]
        keys = list(self.keys)
        return keys[max(0, bisect_right(keys, ms, key=lambda k: k.ms) - 1)]

    def batch(self, pos, source, baseline, end=None):
        # Never join two encoder configurations without their initialisation tags.
        if not self.keys or pos < self.keys[0].pos:
            raise BufferError
        stop = self.end if end is None else end
        restart = None
        if source != self.source:
            for k in self.keys:
                if k.source > source and k.pos >= pos:
                    restart = k
                    stop = min(stop, k.pos)
                    break
        if pos >= stop:
            return pos, baseline, bytearray(), restart if pos == stop else None

        # Read a contiguous run of complete tags. Only a single oversized tag needs a second read.
        block = bytearray(self.read(pos, min(stop - pos, 128 * 1024)))
        cursor = 0
        ms = baseline
        while cursor + 4 <= len(block):
            size = int.from_bytes(block[cursor + 1 : cursor + 4], "big") + 15
            if pos + cursor + size > stop:
                raise BufferError
            if cursor + size > len(block):
                if cursor:
                    break
                block.extend(self.read(pos + len(block), size - len(block)))
            ms = int.from_bytes(block[cursor + 4 : cursor + 7], "big") + (block[cursor + 7] << 24)
            relative = (max(0, ms - baseline) & 0xFFFFFFFF).to_bytes(4, "big")
            block[cursor + 4 : cursor + 8] = relative[1:] + relative[:1]
            cursor += size
        if not cursor:
            raise BufferError
        del block[cursor:]
        pos += cursor
        return pos, ms, block, restart if pos == stop else None


class Player:
    def __init__(self, media_dir, cache, shutdown, send):
        self.cache = cache
        self.media_dir = media_dir
        self.shutdown = shutdown
        self.send = send
        self.revision = 0
        self.target = -1
        self.direct = None
        self.position = 0
        self.state = "wait"
        self.pipe = None
        self.pipe_revision = None
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def _request(self, target, direct=None):
        with self.cache.cv:
            # The worker owns a stream once it takes it. Close any unclaimed replacement.
            if self.direct is not None:
                close_async(self.direct[0])
            self.target = target
            self.direct = direct
            self.revision += 1
            self.cache.cv.notify_all()

    def passthrough(self, fd, first, ended=None):
        self._request(-1, (fd, first, ended))

    def seek(self, ms):
        self._request(ms)

    def direct_play(self, rev, stream):
        fd, first, ended = stream
        try:
            self.start(0, rev)
            self.send("status", text="此视频格式仅支持直播，可以切换画质或刷新。")
            self.write(first, rev)
            while rev == self.revision and not self.shutdown.is_set():
                try:
                    data = fd.read(32768)
                except Exception as error:
                    if ended is None:
                        raise
                    ended.error = error
                    break
                if not data:
                    break
                if ended is not None:
                    ended.received = time.monotonic()
                self.write(data, rev)
        finally:
            if rev == self.revision and not self.shutdown.is_set():
                if ended is not None:
                    ended.set()
                else:
                    self.send("status", text="画面已结束，点刷新重新连接。")
            close_async(fd)

    def timeline(self):
        with self.cache.cv:
            c = self.cache
            if not c.keys:
                return
            self.send(
                "time",
                first=str(c.keys[0].ms),
                last=str(c.latest),
                current=str(max(c.keys[0].ms, self.position)),
                state=self.state,
                ended="1" if c.finished else "0",
            )

    def close(self):
        if self.pipe is not None:
            with suppress(OSError):
                self.pipe.close()
            self.pipe = None

    def matches_pipe(self, name):
        with self.cache.cv:
            return self.target < 0 and self.pipe_revision == (self.revision, name)

    def start(self, start=0, rev=None):
        self.pipe = media_io.create_media_pipe(self.media_dir)
        with self.cache.cv:
            if rev != self.revision:
                return
            self.pipe_revision = rev, self.pipe.name
            archive = self.target >= 0
        self.send("media", name=self.pipe.name, offset=str(start), archive="1" if archive else "0")
        self.pipe.wait_connected(self.shutdown, lambda: rev is not None and rev != self.revision)

    def write(self, data, rev):
        self.pipe.write(data, self.shutdown, lambda: rev != self.revision)

    def play(self, rev, key):
        c = self.cache
        self.start(key.ms, rev)
        pos = key.pos
        self.position = key.ms
        start_clock = time.monotonic()
        self.write(key.init, rev)
        self.state = "play"
        self.send("status", text="已连接")
        while not self.shutdown.is_set() and rev == self.revision:
            with c.cv:
                if pos >= c.end:
                    if c.finished:
                        self.state = "end"
                        self.send("status", text="本段已结束，仍可拖动回看或刷新。")
                        return
                    c.cv.wait(0.18)
                    continue
                pos, ms, data, switch = c.batch(pos, key.source, key.ms)
            if data:
                # Keep the playhead close to presentation time even if VLC reads ahead.
                due = start_clock + (ms - key.ms) / 1000 - 1.2
                while due > time.monotonic() and self.revision == rev and not self.shutdown.is_set():
                    self.shutdown.wait(max(0, min(0.08, due - time.monotonic())))
                self.write(data, rev)
                if rev == self.revision:
                    self.position = ms
            if switch:
                # Keep the timeline continuous at a quality or source change.
                init = switch.init[13:]
                while init:
                    n = int.from_bytes(init[1:4], "big") + 15
                    self.write(stamp(init[:n], switch.ms - key.ms), rev)
                    init = init[n:]
                key = Key(switch.pos, key.ms, switch.init, switch.source)

    def run(self):
        rev = 0
        try:
            while not self.shutdown.is_set():
                with self.cache.cv:
                    if rev == self.revision or (not self.cache.keys and self.direct is None):
                        self.cache.cv.wait(0.2)
                        continue
                    rev = self.revision
                    target = self.target
                    direct, self.direct = self.direct, None
                if self.shutdown.is_set() or rev != self.revision:
                    if direct is not None:
                        close_async(direct[0])
                    continue
                try:
                    if direct is not None:
                        self.direct_play(rev, direct)
                        continue
                    with self.cache.cv:
                        if not self.cache.keys:
                            continue
                        key = self.cache.key(target)
                    self.play(rev, key)
                except BufferError:
                    with self.cache.cv:
                        if self.revision == rev:
                            self.seek(0)
                except BrokenPipeError:
                    self.state = "closed"
                    self.send("status", text="播放中断，可拖动回看或刷新。")
                except Exception:
                    self.state = "closed"
                    self.send("error", text="无法继续播放，请点刷新。")
                finally:
                    self.close()
        finally:
            with self.cache.cv:
                if self.direct is not None:
                    close_async(self.direct[0])
                    self.direct = None
