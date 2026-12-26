"""Room-local source selection for both playback backends. Never persist signed links or request headers."""

import threading
import time
from contextlib import suppress
from urllib.parse import urlsplit

from timeshift import close_async


def _host(stream):
    with suppress(AttributeError, TypeError, ValueError):
        return urlsplit(stream.url).hostname or ""
    return ""


def _variant(detail):
    """Compare only equivalent renditions with explicit, comparable metadata."""
    codec = str(detail.get("vcodec") or detail.get("codec") or "").lower()
    shape = str(detail.get("resolution") or "").lower().replace("×", "x")
    try:
        if "x" in shape:
            w, h = map(int, shape.split("x", 1))
        else:
            w, h = int(detail.get("width", 0)), int(detail.get("height", 0))
        fps = float(detail.get("fps") or detail.get("frameRate") or 0)
        rate = int(
            detail.get("vbitrate") or detail.get("bitrate") or detail.get("v_bit_rate")
            or detail.get("vbitrate_kbps") or 0
        )
    except (ValueError, TypeError, OverflowError):
        return None
    if not codec or min(w, h, fps, rate) <= 0:
        return None
    return (codec, w, h, fps), rate if rate > 100000 else rate * 1000


def economical(streams, details):
    # Keep codec, frame rate, size and transport preferences intact.
    ordered = list(streams)
    groups = {}
    for i, stream in enumerate(ordered):
        variant = _variant(details.get(stream, {}))
        if variant:
            signature, rate = variant
            groups.setdefault((type(stream), signature), []).append((i, rate))
    for group in groups.values():
        for (offset, _), (index, _) in zip(group, sorted(group, key=lambda x: x[1])):
            ordered[offset] = streams[index]
    return ordered


class Candidate:
    """A losing probe may be inside open() or blocked reading its first keyframe."""

    def __init__(self, stream):
        self.stream = stream
        self._lock = threading.Lock()
        self._fd = None
        self._closed = False

    def open(self):
        fd = self.stream.open()
        with self._lock:
            if not self._closed:
                self._fd = fd
                return self
        close_async(fd)
        raise InterruptedError

    def read(self, size):
        if self._closed:
            raise InterruptedError
        return self._fd.read(size)

    def close(self):
        with self._lock:
            if self._closed:
                return
            self._closed = True
            fd = self._fd
        if fd is not None:
            fd.close()


class Routes:
    def __init__(self):
        self.slots = threading.BoundedSemaphore(2)
        self._menu_lock = threading.Lock()
        self._pending_menu = None
        self._running = False
        self.last_host = ""
        self.avoid = ""

    def schedule_menu(self, complete):
        # Keep at most one in-progress lookup and the most recent replacement.
        with self._menu_lock:
            self._pending_menu = complete
            if self._running:
                return
            self._running = True

        def drain():
            while True:
                with self._menu_lock:
                    work, self._pending_menu = self._pending_menu, None
                    if work is None:
                        self._running = False
                        return
                work()

        threading.Thread(target=drain, daemon=True).start()

    def interrupted(self):
        self.avoid = self.last_host


class Attempt:
    """Bound probes across slow open/read calls, including late workers from earlier attempts."""

    HEDGE = 0.65
    TIMEOUT = 10.0

    def __init__(self, routes, current, probe):
        self.routes = routes
        self.current = current
        self.probe = probe
        self.tried = {}
        self.ready = None
        self.finish = None
        self.info = None
        self.host = ""
        self.error = None
        self.deadline = None
        self.details = {}

    def preview(self, key, streams, finish):
        result = self.pick(key, streams)
        if result is None:
            return False
        self.ready = key, result
        self.finish = finish
        return True

    def pick(self, key, streams):
        previous = self.tried.setdefault(key, [])
        budget = min(3 - len(previous), 5 - sum(map(len, self.tried.values())))
        if key == "legacy":
            budget = 1 - len(previous)
        if not self.current() or budget <= 0:
            return None
        choices = [s for s in economical(streams, self.details) if s not in previous]
        if self.routes.avoid:
            # Prefer another host without promoting an HLS fallback above FLV.
            transports = list(dict.fromkeys(map(type, choices)))
            choices.sort(key=lambda s: (transports.index(type(s)), _host(s) == self.routes.avoid))
        choices = choices[:budget]
        if not choices:
            return None
        cv = threading.Condition()
        active = set()
        winner = None
        closed = False
        now = time.monotonic()
        if self.deadline is None:
            self.deadline = now + 18.0
        deadline = min(self.deadline, now + self.TIMEOUT)

        def run(candidate):
            nonlocal winner
            result = None
            try:
                if self.current():
                    result = self.probe(candidate)
            except Exception as error:
                # A broken provider must not prevent another CDN from winning.
                with cv:
                    self.error = self.error or error
            finally:
                with cv:
                    active.remove(candidate)
                    if result and not closed and not winner and time.monotonic() < deadline:
                        winner = candidate.stream, result
                        result = None
                    self.routes.slots.release()
                    cv.notify()
                if result:
                    close_async(result[0])

        with cv:
            launch = 0
            while self.current() and time.monotonic() < deadline:
                if winner:
                    closed = True
                    for loser in active:
                        close_async(loser)
                    self.host = _host(winner[0])
                    return winner[1]
                if not active and not choices:
                    break
                if choices and (not active or time.monotonic() >= launch):
                    if self.routes.slots.acquire(blocking=False):
                        stream = choices.pop(0)
                        previous.append(stream)
                        candidate = Candidate(stream)
                        active.add(candidate)
                        launch = time.monotonic() + self.HEDGE
                        try:
                            threading.Thread(target=run, args=(candidate,), daemon=True).start()
                        except RuntimeError:
                            self.routes.slots.release()
                            active.remove(candidate)
                        continue
                cv.wait(0.05)
            closed = True
            if winner:
                close_async(winner[1][0])
            for loser in active:
                close_async(loser)
            if active or choices:
                self.error = TimeoutError("stream candidate timed out")
        return None
