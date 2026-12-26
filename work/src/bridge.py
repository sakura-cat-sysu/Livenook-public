"""Local companion for VLC. Uses public live-room URLs only."""

import asyncio
import errno
import json
import logging
import os
import queue
import re
import signal
import sys
import threading
import time
from contextlib import ExitStack, suppress
from pathlib import Path

# Isolated mode omits the script directory from sys.path on macOS.
ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from runtime_paths import configure_runtime

configure_runtime(ROOT)

import room_links
from extra_live import metadata_session
from room_links import BASE, KS_ROOT, douyin_room
from selectors_live import label
from stream_routes import Attempt, Routes
from timeshift import Cache, Player, close_async, packets

logger = logging.getLogger(__name__)
lock = threading.Lock()
shutdown = threading.Event()
chat_version = 0
chat_hints = {}
chat_hints_ready = threading.Event()
controls = queue.Queue()


def send(kind, **fields):
    with lock:
        print(json.dumps(dict(kind=kind, **fields), ensure_ascii=False), flush=True)


def notice(text):
    send("status", text=text)


class RoomError(ValueError):
    def __init__(self, code, detail=""):
        super().__init__(detail or code)
        self.code = code


def _classify_exception(error):
    if error is None:
        return ""
    if isinstance(error, RoomError):
        return error.code
    text = f"{type(error).__name__}: {error}".lower()
    if any(k in text for k in ("403", "forbidden", "429", "too many", "rate limit", "denied")):
        return "restricted"
    if any(
        k in text
        for k in (
            "timeout",
            "timed out",
            "connection",
            "dns",
            "gaierror",
            "ssl",
            "eof",
            "reset",
            "network",
            "unreachable",
            "proxy",
        )
    ):
        return "network"
    return ""


def _sync_bili_chat_auth(site, auth):
    if site != "bili":
        return False
    from auth_live import bili_cookie_header

    new_cookie = bili_cookie_header(auth)
    old_cookie = str(chat_hints.get("bili_cookie") or "")
    if new_cookie:
        chat_hints["bili_cookie"] = new_cookie
    else:
        chat_hints.pop("bili_cookie", None)
    return new_cookie != old_cookie


def normalize(raw, platform):
    return room_links.normalize(raw, platform, notify=notice)


def douyin_info(rid):
    room = douyin_room(rid)
    web_id = (room.get("owner") or {}).get("web_rid") or room.get("web_rid")
    stream = room.get("stream_url") or {}
    return str(web_id or ""), stream.get("rtmp_pull_url") or ""


def chat_emit(kind, **fields):
    if kind == "chatStatus":
        send("chatStatus", text=fields.get("text", ""))
    elif kind == "msg":
        send("msg", name=fields.get("name", "观众"), text=fields.get("text", ""))
    elif kind == "chatError":
        send("chatError")


async def guest_chat(site, rid, url, legacy, version):
    from chat_live import run_guest_chat

    def is_active():
        return version == chat_version and not shutdown.is_set()

    await run_guest_chat(
        site, rid, url, legacy, chat_hints, chat_hints_ready, chat_emit, is_active
    )


def opened(stream):
    # A platform may return an HTML error page even for an HTTP 200.
    fd = stream.open()
    try:
        first = fd.read(8192)
        is_ts = first.startswith(b"G") and first[188:189] == b"G"
        is_mp4 = first[4:8] in (b"ftyp", b"styp")
        if not (first.startswith(b"FLV") or is_ts or is_mp4):
            raise ValueError("not a video stream")
        return fd, first
    except Exception:
        close_async(fd)
        raise


async def chat_loop(site, rid, url, legacy):
    version = -1
    task = None
    while not shutdown.is_set():
        if version != chat_version:
            version = chat_version
            if task and not task.done():
                task.cancel()
                with suppress(asyncio.CancelledError, Exception):
                    await task
            task = asyncio.create_task(guest_chat(site, rid, url, legacy, version))
        await asyncio.sleep(0.3)
    if task:
        task.cancel()
        with suppress(asyncio.CancelledError, Exception):
            await task


def inputs():
    for line in sys.stdin:
        if len(line) > 16384:
            continue
        with suppress(ValueError):
            obj = json.loads(line)
            if isinstance(obj, dict):
                controls.put(obj)
    shutdown.set()


def first_key(stream, *, grouped=False):
    fd, first = opened(stream)
    if not first.startswith(b"FLV"):
        return fd, None, first, None
    try:
        tags = packets(first, fd, grouped=grouped)
        deadline = time.monotonic() + 10
        for item in tags:
            tag, init = item[0] if grouped else item
            if init:
                return fd, tags, tag, init
            if time.monotonic() > deadline:
                break
        raise ValueError("no keyframe")
    except Exception:
        close_async(fd)
        raise


def _emit_room_info(info):
    send("info", name=str(info.author or "")[:80], title=str(info.title or "")[:160])


def resolve(
    site, rid, url, legacy, wanted, strict=False, listing=None, *,
    auth=None, on_auth=None, out_locked=None, attempt=None,
):
    from streamlink import Streamlink
    from streamlink.stream.http import HTTPStream

    from quality import RoomInfo, menu

    session = Streamlink({"http-timeout": 10, "stream-timeout": 12}, plugins_builtin=False)

    # Only a live Room can deliver a second menu event to the caller.
    menu_attempt = attempt
    if attempt is None:
        attempt = Attempt(Routes(), lambda: not shutdown.is_set(), first_key)

    groups = {}
    info = None
    reflow_legacy = None
    lookup_error = ""
    try:
        if url:
            try:
                if site in ("douyu", "bili", "ks"):
                    from extra_live import extra_menu

                    info, groups, _ = extra_menu(
                        site, rid, session, RoomInfo(site), wanted, listing,
                        auth=auth, on_auth=on_auth, attempt=menu_attempt,
                    )
                else:
                    info, groups, _ = menu(site, url, session)
                if attempt.current():
                    _emit_room_info(info)
            except Exception as error:
                # The legacy source can still work if plugin metadata is unavailable.
                lookup_error = lookup_error or _classify_exception(error)
                logger.debug("%s quality lookup failed (%s)", site, type(error).__name__)
        if site == "dy" and not groups and legacy and legacy.isdigit():
            try:
                room = douyin_room(legacy)
                reflow_info = RoomInfo("dy")
                reflow_info.douyin_room_data(room)
                reflow_groups = reflow_info.streams(session, {})
                if reflow_groups:
                    info, groups = reflow_info, reflow_groups
                    if attempt.current():
                        _emit_room_info(info)
                elif not info and (
                    reflow_info.author or reflow_info.title or reflow_info.room_id or reflow_info.offline
                ):
                    info = reflow_info
                stream_url = room.get("stream_url") or {}
                reflow_legacy = stream_url.get("rtmp_pull_url") or ""
            except Exception as error:
                lookup_error = lookup_error or _classify_exception(error)
                logger.debug("dy reflow quality lookup failed (%s)", type(error).__name__)
    finally:
        current = attempt.current()
        if current and info:
            if site == "douyu" and info.room_id:
                chat_hints["douyu_rid"] = info.room_id
            elif site == "bili" and info.room_id:
                chat_hints["bili_rid"] = info.room_id
            elif site == "ks" and info.stream_id:
                chat_hints["ks_stream_id"] = info.stream_id
            elif site == "dy":
                if info.room_id:
                    chat_hints["dy_room_id"] = info.room_id
                if info.ttwid:
                    chat_hints["dy_ttwid"] = info.ttwid
        if current:
            chat_hints_ready.set()

    if not current:
        raise InterruptedError
    menu_keys = info.menu_keys if (info and info.menu_keys) else groups
    options = info.options(menu_keys) if info else []
    if out_locked is not None:
        out_locked[:] = list(info.locked) if info else []
    if attempt.ready:
        key, result = attempt.ready
        attempt.info = info
        attempt.ready = None
        return key, options, result
    if strict and wanted:
        keys = [wanted] if wanted in groups else []
    else:
        keys = list(groups)
        if wanted in groups:
            keys.remove(wanted)
            keys.insert(0, wanted)
    for key in keys:
        if not attempt.current():
            raise InterruptedError
        if site == "dy" and info:
            for stream in groups[key]:
                attempt.details[stream] = info.variants.get(getattr(stream, "url", ""), {})
        result = attempt.pick(key, groups[key])
        if result:
            return key, options, result
    stream_error = _classify_exception(attempt.error)
    if not groups and info and (info.offline or info.replay):
        raise RoomError("offline" if info.offline else "replay")
    if stream_error == "restricted":
        raise RoomError("restricted")
    if strict and wanted and wanted != "legacy":
        raise RoomError("quality", "unavailable quality")
    if site == "hy":
        from realurl.huya_video import get_real_url

        legacy = get_real_url(rid)
    if site == "dy" and legacy and legacy.isdigit():
        if reflow_legacy is not None:
            legacy = reflow_legacy
        else:
            _, legacy = douyin_info(legacy)
    if isinstance(legacy, str) and legacy.startswith(("https://", "http://")):
        if "legacy" not in groups:
            options.append(["legacy", label("legacy")])
        try:
            stream = HTTPStream(session, legacy)
            result = attempt.pick("legacy", [stream])
            if result:
                return "legacy", options, result
            stream_error = stream_error or _classify_exception(attempt.error)
        except Exception as error:
            stream_error = stream_error or _classify_exception(error)
    if info and info.replay:
        raise RoomError("replay", "room replay")
    reason = stream_error or lookup_error or "no_source"
    raise RoomError(reason, "no source")


class DirectEnd(threading.Event):
    error = None
    received = 0.0


class Room:
    RECONNECT_BACKOFFS = (1.5, 3.0, 6.0)
    END_NOTICE = "直播已结束或连接中断，仍可拖动回看，或点刷新重新连接。"

    def __init__(self, site, rid, url, legacy, media_dir, listing=None, auth=None):
        self.routes = Routes()
        self.selected_manually = False
        self.menu_complete = False
        self.lookup = None
        self.direct_end = None
        self.recovery_pipe = None
        self.current_stream = None
        self.last_progress = 0.0
        self.listing = listing
        self.site, self.rid, self.url, self.legacy = site, rid, url, legacy
        self.auto_reconnect = bool(url or legacy)
        self.dvr = Cache(media_dir=media_dir)
        self.player = Player(media_dir, self.dvr, shutdown, send)
        self.active = 0
        self.serial = 0
        self.dvr_source = 0
        self.busy = False
        self.quality = ""
        self.menu = []
        self.locked = []
        self.auth = dict(auth) if isinstance(auth, dict) else {}
        self.pending_auth_refresh = None
        self.raw = False
        self.guard = threading.RLock()

    @property
    def logged_in(self):
        return bool(self.auth)

    @property
    def _preferred_quality(self):
        return self.quality if self.quality != "legacy" else ""

    def _label_for(self, key):
        for item_key, title in self.menu:
            if item_key == key:
                return title.split(" · ", 1)[0]
        return label(key) if key else ""

    def update_auth(self, new_auth):
        global chat_version
        with self.guard:
            self.auth = dict(new_auth) if isinstance(new_auth, dict) else {}
        if _sync_bili_chat_auth(self.site, self.auth):
            chat_version += 1
        send(
            "auth",
            site=self.site,
            payload=json.dumps(self.auth, ensure_ascii=False) if self.auth else "",
        )

    def state(self):
        send(
            "quality",
            selected=self.quality,
            options=json.dumps(self.menu, ensure_ascii=False),
            locked=json.dumps(self.locked, ensure_ascii=False),
            loggedIn="1" if self.logged_in else "0",
            busy="1" if self.busy else "0",
        )

    def request(self, mode, wanted=""):
        with self.guard:
            if self.busy:
                return
            self.lookup = None
            self.serial += 1
            self.busy = True
            self.state()
            notice(
                {
                    "refresh": "正在刷新直播源和聊天…",
                    "quality": "正在切换清晰度…",
                    "recover": "正在恢复当前画质…",
                    "auth": "正在更新清晰度…",
                    "start": "正在获取直播源和清晰度…",
                }[mode]
            )
            threading.Thread(target=self.open, args=(self.serial, mode, wanted), daemon=True).start()

    def _attempt(self):
        token = self.lookup = object()
        return Attempt(
            self.routes,
            lambda: not shutdown.is_set() and self.lookup is token,
            lambda stream: first_key(stream, grouped=True),
        )

    def _finish_menu(self, attempt, reuse=False):
        self.routes.last_host = attempt.host
        self.routes.avoid = ""
        if self.pending_auth_refresh is not None:
            # The next lookup will use the new account, even when logging out.
            self.menu_complete = False
            return
        if not attempt.finish:
            self.menu_complete = True
            return
        if reuse and any(key == self.quality for key, _ in self.previous_menu):
            self.menu = self.previous_menu
            self.locked = [key for key in self.previous_locked if key != self.quality]
            if self.menu_complete:
                return
        self.menu_complete = False

        def complete():
            if not attempt.current():
                return
            try:
                groups = attempt.finish()
                info = attempt.info
                options = info.options(info.menu_keys or groups)
            except Exception as error:
                # Keep the validated selection when optional metadata fails.
                logger.debug("%s menu incomplete (%s)", self.site, type(error).__name__)
                return
            with self.guard:
                if not attempt.current() or self.busy or self.quality not in groups:
                    return
                if self.site == "bili" and info.room_id:
                    chat_hints["bili_rid"] = info.room_id
                _emit_room_info(info)
                self.menu, self.locked = options, list(info.locked)
                self.menu_complete = True
                self.state()

        self.routes.schedule_menu(complete)

    def _resolve_once(self, wanted, strict, out_locked, attempt):
        with self.guard:
            auth_snapshot = dict(self.auth) if self.auth else None

        def update_if_current(auth):
            with self.guard:
                if attempt.current() and self.pending_auth_refresh is None:
                    self.menu_complete = False
                    self.update_auth(auth)

        try:
            return resolve(
                self.site, self.rid, self.url, self.legacy, wanted, strict, self.listing,
                auth=auth_snapshot, on_auth=update_if_current, out_locked=out_locked, attempt=attempt,
            )
        finally:
            if attempt.ready:
                close_async(attempt.ready[1][0])
                attempt.ready = None

    def _sleep_reconnect(self, seconds, version):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            if shutdown.is_set():
                return False
            with self.guard:
                if self.active != version:
                    return False
            time.sleep(min(0.12, max(0.02, deadline - time.monotonic())))
        return not shutdown.is_set()

    def _refresh_listing(self):
        if not self.listing:
            return
        with suppress(Exception):
            current = directory().get(self.rid)
            if current:
                self.listing = current

    def _accept_source(self, key, menu, locked, tags, tag, init, fd):
        # Called under guard. Commit the selection only after the first cache write succeeds.
        if tags is not None:
            self.dvr.append(tag, init, self.dvr_source + 1)
            self.dvr_source += 1
        if self.current_stream:
            close_async(self.current_stream)
        self.current_stream = fd
        self.last_progress = time.monotonic()
        self.raw = tags is None
        self.previous_menu, self.previous_locked = self.menu, self.locked
        self.menu, self.quality, self.locked = menu, key, locked

    def _start_passthrough(self, fd, first, stream_cleanup):
        self.direct_end = DirectEnd()
        self.player.passthrough(fd, first, self.direct_end)
        stream_cleanup.pop_all()  # Player now owns the stream.
        send("raw")

    def check_stream_progress(self):
        # FLV network ingest continues even while watching the archive. Never time out
        # a direct stream blocked by normal decoder backpressure or a user pause.
        with self.guard:
            if self.current_stream and not self.raw and time.monotonic() - self.last_progress >= 18:
                close_async(self.current_stream)
                self.current_stream = None

    def _consume(self, version, tags):
        if tags is None:
            ended = self.direct_end
            while not ended.wait(0.15):
                if self.active != version or shutdown.is_set():
                    return False
            if ended.error:
                raise ended.error
            return True
        for batch in tags:
            with self.guard:
                if self.active != version or shutdown.is_set():
                    return False
                try:
                    before = self.dvr.latest
                    self.dvr.append_batch(batch, self.dvr_source)
                    if self.dvr.latest > before:
                        self.last_progress = time.monotonic()
                except OSError:
                    # A failing cache must not start a new network lookup.
                    return False
        return True

    def _stream_and_reconnect(self, version, stream_cleanup, tags):
        end_notice = self.END_NOTICE
        reconnect_failed = "自动重连失败，仍可拖动回看，或点刷新手动重试。"
        reconnect_attempt = 0
        while not shutdown.is_set():
            segment_started = time.monotonic()
            start_ms = self.dvr.latest
            try:
                if not self._consume(version, tags):
                    return "回看缓存写入失败，请检查磁盘空间后刷新。"
            except Exception as error:
                logger.debug("%s active stream interrupted (%s)", self.site, type(error).__name__)
                if _classify_exception(error) == "restricted":
                    return "平台暂时限制了本次访问，请稍后刷新。"
            stream_cleanup.close()
            with self.guard:
                if self.active != version or shutdown.is_set() or not self.auto_reconnect:
                    return end_notice
                self.routes.interrupted()
                self.current_stream = None
                retry_wanted = self.quality
                if tags is None:
                    sustained = self.direct_end.received - segment_started >= 15.0
                else:
                    sustained = (
                        time.monotonic() - segment_started >= 15.0 and self.dvr.latest - start_ms >= 12000
                    )
            if sustained:
                reconnect_attempt = 0
            while reconnect_attempt < len(self.RECONNECT_BACKOFFS):
                delay = self.RECONNECT_BACKOFFS[reconnect_attempt]
                reconnect_attempt += 1
                notice(
                    f"连接中断，正在自动重连（第 {reconnect_attempt}/{len(self.RECONNECT_BACKOFFS)} 次）…"
                )
                if not self._sleep_reconnect(delay, version):
                    return end_notice
                while True:
                    with self.guard:
                        if self.active != version or shutdown.is_set():
                            return end_notice
                        if not self.busy:
                            attempt = self._attempt()
                            break
                    if not self._sleep_reconnect(0.15, version):
                        return end_notice
                try:
                    self._refresh_listing()
                    new_locked = []
                    new_key, new_menu, new_result = self._resolve_once(
                        retry_wanted, self.selected_manually, new_locked, attempt
                    )
                    new_fd, new_tags, new_tag, new_init = new_result
                except RoomError as error:
                    if error.code == "offline":
                        return "主播已下播。" if self.raw else "主播已下播，仍可拖动回看已缓存内容。"
                    if error.code in ("restricted", "replay"):
                        return "平台当前未提供可用直播源，请稍后刷新。"
                    continue
                except Exception:
                    continue

                stream_cleanup.callback(close_async, new_fd)
                with self.guard:
                    if self.active != version or shutdown.is_set():
                        return end_notice
                    if not attempt.current():
                        stream_cleanup.close()
                        continue
                    was_raw = self.raw
                    self._accept_source(new_key, new_menu, new_locked, new_tags, new_tag, new_init, new_fd)
                    self._finish_menu(attempt, reuse=True)
                    self.state()
                    if was_raw and not self.raw:
                        self.player.seek(-1)
                    if self.raw:
                        self._start_passthrough(new_fd, new_tag, stream_cleanup)
                notice("直播连接已自动恢复")
                tags = new_tags
                break
            else:
                return "自动重连失败，请点刷新手动重试。" if self.raw else reconnect_failed
        return end_notice

    def open(self, version, mode, wanted):
        # Each resolved stream belongs to this worker until handed off to Player.
        stream_cleanup = ExitStack()
        next_auth_refresh = None
        end_notice = self.END_NOTICE
        try:
            if mode == "refresh":
                self._refresh_listing()
            locked = []
            with self.guard:
                attempt = self._attempt()
            strict = mode in ("quality", "recover")
            key, menu, result = self._resolve_once(wanted, strict, locked, attempt)
            fd, tags, tag, init = result
            stream_cleanup.callback(close_async, fd)
            with self.guard:
                if not attempt.current():
                    return
                if mode == "recover" and not self.player.matches_pipe(self.recovery_pipe):
                    # A user seek can replace the output while the recovery lookup is in flight.
                    self.busy = False
                    self.state()
                    next_auth_refresh, self.pending_auth_refresh = self.pending_auth_refresh, None
                    return
                self._accept_source(key, menu, locked, tags, tag, init, fd)
                self.active = version
                self.busy = False
                if mode != "recover":
                    self.selected_manually = mode == "quality" or (
                        (self.selected_manually or mode == "auth") and bool(wanted) and wanted == key
                    )
                self._finish_menu(attempt, reuse=mode in ("quality", "recover"))
                self.state()
                if mode == "quality":
                    notice(f"已切换至「{self._label_for(key)}」")
                elif mode == "auth" and self.logged_in:
                    chosen = self._label_for(key)
                    if wanted and key != wanted:
                        notice(f"当前账号暂不支持该档位，已切至「{chosen}」")
                    else:
                        notice(f"登录成功，已切换至「{chosen}」")
                elif mode == "refresh":
                    notice(f"已刷新直播源（{self._label_for(key)}）")
                next_auth_refresh, self.pending_auth_refresh = self.pending_auth_refresh, None
                if self.raw:
                    self._start_passthrough(fd, tag, stream_cleanup)
                else:
                    self.player.seek(-1)
            if next_auth_refresh is not None:
                self.request("auth", next_auth_refresh)
                next_auth_refresh = None
            end_notice = self._stream_and_reconnect(version, stream_cleanup, tags)
        except Exception as error:
            with self.guard:
                if self.active == version and isinstance(error, OSError):
                    end_notice = "回看缓存写入失败，请检查磁盘空间后刷新。"
                if self.active != version:
                    self.open_failed(version, mode, wanted, error)
                if not self.busy and self.pending_auth_refresh is not None:
                    next_auth_refresh = self.pending_auth_refresh
                    self.pending_auth_refresh = None
        finally:
            stream_cleanup.close()
            with self.guard:
                if self.active == version:
                    self.current_stream = None
                if self.active == version and self.raw and not shutdown.is_set():
                    notice(end_notice)
                if self.active == version and not self.raw and not shutdown.is_set():
                    with self.dvr.cv:
                        self.dvr.finished = True
                        self.dvr.cv.notify_all()
                    notice(end_notice)
            if next_auth_refresh is not None and not shutdown.is_set():
                self.request("auth", next_auth_refresh)

    def open_failed(self, version, mode, wanted="", error=None):
        # A stale worker must not overwrite the new selection or its busy indicator.
        if self.serial != version or shutdown.is_set():
            return
        self.busy = False
        self.state()
        code = _classify_exception(error)
        if isinstance(error, OSError) and error.errno == errno.ENOSPC:
            reason = "回看缓存写入失败，请检查磁盘空间后刷新。"
        elif mode == "quality":
            target = self._label_for(wanted)
            current = self._label_for(self.quality)
            if target and current:
                reason = f"切换到「{target}」失败（源暂不可用），已保留「{current}」播放。"
            else:
                reason = "此画质暂时不可用，已保留原播放。"
        elif self.active:
            if code == "offline":
                reason = "主播当前已下播，保留已有回看缓存。"
            elif code == "network":
                reason = "刷新超时或网络异常，保留上次的播放与缓存。"
            else:
                reason = "刷新失败，保留上次的播放与缓存。"
        elif code == "offline":
            reason = "主播当前未开播，开播后点刷新即可观看。"
        elif code == "replay":
            reason = "该房间当前为轮播或录像状态，暂无法获取直播流。"
        elif code == "network":
            reason = "连接平台超时或网络异常，请检查网络后刷新重试。"
        elif code == "restricted":
            reason = "平台暂时限制了本次访问（限流或风控），请稍后刷新或点「打开官网」。"
        elif self.site == "ks":
            reason = "快手未返回该房间的公开视频（可能触发游客限制），可点「打开官网」或稍后刷新。"
        else:
            reason = "未获取到直播画面，请检查房间号或稍后刷新重试。"
        send("error", text=reason)

    def command(self, obj):
        global chat_version
        op = obj.get("op")
        value = obj.get("value")
        if op == "chat":
            chat_version += 1
        elif op == "seek":
            with self.guard, suppress(ValueError, TypeError, OverflowError):
                if not self.raw:
                    self.player.seek(int(value))
        elif (
            op == "quality"
            and value != self.quality
            and value not in self.locked
            and any(key == value for key, _ in self.menu)
        ):
            self.request("quality", value)
        elif op == "auth" and self.site in ("bili", "douyu"):
            from auth_live import parse_auth

            raw_payload = ""
            wanted = ""
            if isinstance(value, str) and value.strip():
                wrapped = None
                with suppress(ValueError):
                    wrapped = json.loads(value)
                if isinstance(wrapped, dict) and ("payload" in wrapped or "wanted" in wrapped):
                    raw_payload = wrapped.get("payload") or ""
                    wanted = str(wrapped.get("wanted") or "")
                else:
                    raw_payload = value
            new_auth = parse_auth(self.site, raw_payload)
            with self.guard:
                if _sync_bili_chat_auth(self.site, new_auth):
                    chat_version += 1
                self.auth = new_auth
                self.menu_complete = False
                if self.busy:
                    self.pending_auth_refresh = wanted
                    return
                self.request("auth", wanted)
        elif op == "refresh" and not self.busy:
            if isinstance(value, str) and value.startswith("media:"):
                with self.guard:
                    if self.raw and self.direct_end and self.direct_end.is_set():
                        return
                    if self.current_stream and self.player.matches_pipe(value[6:]):
                        self.recovery_pipe = value[6:]
                        self.routes.interrupted()
                        self.request("recover", self.quality)
                return
            for key in ("ks_stream_id", "dy_room_id", "dy_ttwid"):
                chat_hints.pop(key, None)
            chat_hints_ready.clear()
            chat_version += 1
            self.request("refresh", self._preferred_quality)


def directory():
    from extra_live import ks_directory

    with metadata_session(8) as session:
        return ks_directory(session)


def run():
    signal.signal(signal.SIGTERM, lambda *_: shutdown.set())
    signal.signal(signal.SIGINT, lambda *_: shutdown.set())
    parent = os.getppid()
    site_arg = sys.argv[1]
    auth = {}
    try:
        raw = sys.stdin.readline().strip()
        if "--auth-stdin" in sys.argv[3:]:
            auth_line = sys.stdin.readline().strip()
            if site_arg in ("bili", "douyu") and auth_line:
                from auth_live import parse_auth

                auth = parse_auth(site_arg, auth_line)
        listing = None
        if site_arg == "ks" and raw == KS_ROOT:
            choices = directory()
            if not choices:
                send("invalid", text="快手首页暂时没有可播放的公开推荐。")
                return
            rows = [
                [code, str(v["author"].get("name") or code)[:48], str(v.get("caption") or "")[:58]]
                for code, v in choices.items()
            ]
            send("chooseKS", options=json.dumps(rows, ensure_ascii=False))
            choice = json.loads(sys.stdin.readline())
            if choice.get("op") != "chooseKS" or choice.get("value") not in choices:
                return
            site, rid = "ks", choice["value"]
            listing = choices[rid]
            del choices
        else:
            site, rid = normalize(raw, site_arg)
        if site != site_arg:
            raise ValueError
    except Exception:
        send("invalid", text="无法识别。请粘贴电脑端直播间网址或输入房间号。")
        return
    legacy = ""
    if site == "dy" and re.fullmatch(r"[0-9]{19}", rid):
        notice("正在解析抖音分享的房间 ID…")
        try:
            legacy = rid
            rid, _ = douyin_info(rid)
            if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", rid):
                rid = ""
        except Exception:
            send("invalid", text="分享链接无法解析。请改用电脑端直播间网址。")
            return
    url = BASE[site] + rid if rid else ""
    if site == "ks" and listing and listing.get("id"):
        chat_hints["ks_stream_id"] = str(listing["id"])
    if site == "bili" and auth:
        _sync_bili_chat_auth(site, auth)
    send("room", site=site, url=url)
    # Preload streamlink on the main thread before concurrent chat and media workers start.
    with suppress(Exception):
        from streamlink import Streamlink as _  # noqa: F401
        from streamlink.stream.hls import HLSStream as _  # noqa: F401
        from streamlink.stream.http import HTTPStream as _  # noqa: F401
    if url or legacy:
        threading.Thread(
            target=lambda: asyncio.run(chat_loop(site, rid, url, legacy)), daemon=True
        ).start()
    room = Room(site, rid, url, legacy, sys.argv[2], listing, auth=auth)
    threading.Thread(target=inputs, daemon=True).start()
    room.request("start")
    deadline = 0
    try:
        while not shutdown.is_set() and os.getppid() == parent:
            if time.monotonic() >= deadline:
                room.check_stream_progress()
                with room.guard:
                    if not room.raw:
                        room.player.timeline()
                deadline = time.monotonic() + 0.55
            try:
                room.command(controls.get(timeout=0.18))
            except queue.Empty:
                pass
    finally:
        shutdown.set()
        with room.dvr.cv:
            room.dvr.cv.notify_all()
        room.player.thread.join(timeout=3)
        room.dvr.file.close()


if __name__ == "__main__":
    run()
