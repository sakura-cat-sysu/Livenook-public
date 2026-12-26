"""Unified public guest live-chat transports for all five supported platforms.

All transports are read-only, anonymous (no user login or personal browser cookies),
and rely solely on Python 3.14 stdlib, bundled vendor packages, and macOS libcompression.
"""

import asyncio
import ctypes
import hashlib
import json
import logging
import re
import secrets
import socket
import ssl
import struct
import time
import urllib.parse
import zlib
from collections import deque
from contextlib import suppress

from extra_live import (
    BILI_API,
    BROWSER_UA,
    bili_room,
    douyu_room,
    ks_room,
    metadata_session,
)
from huya_live import Huya
from room_links import BASE

logger = logging.getLogger(__name__)

# Maximum decompressed bytes per network frame to prevent decompression bombs.
MAX_DECOMPRESSED_BYTES = 8 * 1024 * 1024
MAX_BILI_PACKETS = 4096
MAX_BILI_NESTING = 2

DOUYU_PORTS = (8506, 8503, 8504, 8505, 8501, 8502)

BILI_MIXIN_KEY_TAB = (
    46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
    27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
    37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
    22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52,
)
BILI_MASK_RE = re.compile(r"\*{2,}|＊{2,}")

KS_FEED_URLS = (
    "https://livev.m.chenzhongtech.com/wap/live/feed",
    "https://m.gifshow.com/wap/live/feed",
)
KS_MOBILE_UA = (
    "Mozilla/5.0 (Linux; Android 16; Mobile) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/139.0 Mobile Safari/537.36"
)

DY_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36"
)
DY_WS_HOSTS = (
    "webcast100-ws-web-lq.douyin.com",
    "webcast100-ws-web-hl.douyin.com",
)
DY_VERSION_CODE = "180800"
DY_SDK_VERSION = "1.0.15"
XBOGUS_ALPHABET = "Dkdpgh4ZKsQB80/Mfvw36XI1R25+WUAlEi7NLboqYTOPuzmFjJnryx9HVGcaStCe"

# Process-level anonymous caches (guest fingerprints / WBI public signing keys).
_bili_buvid = ("", "")
_bili_wbi = ("", "", 0.0)
_dy_user_unique_id = ""


class RoomOfflineError(Exception):
    """Raised when the room is confirmed offline and chat polling should pause."""


# ---------------------------------------------------------------------------
# macOS native libcompression Brotli codec (zero external dependencies)
# ---------------------------------------------------------------------------
class _CompressionStream(ctypes.Structure):
    _fields_ = [
        ("dst_ptr", ctypes.c_void_p),
        ("dst_size", ctypes.c_size_t),
        ("src_ptr", ctypes.c_void_p),
        ("src_size", ctypes.c_size_t),
        ("state", ctypes.c_void_p),
    ]


_COMPRESSION_BROTLI = 0xB02
_COMPRESSION_STREAM_ENCODE = 0
_COMPRESSION_STREAM_DECODE = 1
_COMPRESSION_STREAM_FINALIZE = 1
_COMPRESSION_STATUS_OK = 0
_COMPRESSION_STATUS_END = 1


def _load_libcompression():
    try:
        lib = ctypes.CDLL("/usr/lib/libcompression.dylib")
        lib.compression_stream_init.argtypes = [
            ctypes.POINTER(_CompressionStream),
            ctypes.c_int,
            ctypes.c_int,
        ]
        lib.compression_stream_init.restype = ctypes.c_int
        lib.compression_stream_process.argtypes = [
            ctypes.POINTER(_CompressionStream),
            ctypes.c_int,
        ]
        lib.compression_stream_process.restype = ctypes.c_int
        lib.compression_stream_destroy.argtypes = [ctypes.POINTER(_CompressionStream)]
        lib.compression_stream_destroy.restype = ctypes.c_int
        return lib
    except OSError:
        return None


_LIBCOMPRESSION = _load_libcompression()


def _load_python_brotli():
    if _LIBCOMPRESSION is not None:
        return None
    try:
        import brotli as mod

        dec = mod.Decompressor()
        # Only enable Python Brotli if output_buffer_limit streaming cap is supported.
        dec.process(b"", output_buffer_limit=16)
        return mod
    except Exception:
        return None


_PYTHON_BROTLI = _load_python_brotli()


def has_brotli() -> bool:
    return _LIBCOMPRESSION is not None or _PYTHON_BROTLI is not None


def _brotli_process(data: bytes, operation: int, max_bytes: int = MAX_DECOMPRESSED_BYTES) -> bytes:
    if _LIBCOMPRESSION is None:
        raise RuntimeError("libcompression unavailable")
    stream = _CompressionStream()
    if _LIBCOMPRESSION.compression_stream_init(ctypes.byref(stream), operation, _COMPRESSION_BROTLI) != 0:
        raise RuntimeError("compression_stream_init failed")
    try:
        src_buf = ctypes.create_string_buffer(data, len(data)) if data else None
        stream.src_ptr = ctypes.addressof(src_buf) if src_buf is not None else 0
        stream.src_size = len(data)
        chunk_size = 65536
        dst_buf = ctypes.create_string_buffer(chunk_size)
        out = bytearray()
        for _ in range(512):
            stream.dst_ptr = ctypes.addressof(dst_buf)
            stream.dst_size = chunk_size
            status = _LIBCOMPRESSION.compression_stream_process(
                ctypes.byref(stream), _COMPRESSION_STREAM_FINALIZE
            )
            produced = chunk_size - stream.dst_size
            if produced:
                if len(out) + produced > max_bytes:
                    raise ValueError("brotli output exceeds cap")
                out.extend(dst_buf.raw[:produced])
            if status == _COMPRESSION_STATUS_END:
                return bytes(out)
            if status != _COMPRESSION_STATUS_OK or produced == 0:
                raise ValueError(f"brotli status={status}")
        raise ValueError("brotli iteration cap exceeded")
    finally:
        _LIBCOMPRESSION.compression_stream_destroy(ctypes.byref(stream))


def brotli_decompress(data: bytes, max_bytes: int = MAX_DECOMPRESSED_BYTES) -> bytes:
    if _LIBCOMPRESSION is not None:
        return _brotli_process(data, _COMPRESSION_STREAM_DECODE, max_bytes=max_bytes)
    if _PYTHON_BROTLI is None:
        raise RuntimeError("brotli unavailable")
    dec = _PYTHON_BROTLI.Decompressor()
    out = bytearray()
    chunk_limit = 65536
    view = memoryview(data)
    pos = 0
    while True:
        piece = bytes(view[pos : pos + 32768]) if dec.can_accept_more_data() and pos < len(view) else b""
        pos += len(piece)
        produced = dec.process(piece, output_buffer_limit=chunk_limit)
        if produced:
            if len(out) + len(produced) > max_bytes:
                raise ValueError("brotli output exceeds cap")
            out.extend(produced)
        if dec.is_finished():
            return bytes(out)
        if not produced and (pos >= len(view) or not dec.can_accept_more_data()):
            raise ValueError("brotli truncated or stalled")


def brotli_compress(data: bytes) -> bytes:
    if _LIBCOMPRESSION is not None:
        return _brotli_process(data, _COMPRESSION_STREAM_ENCODE, max_bytes=max(65536, len(data) * 2))
    if _PYTHON_BROTLI is not None:
        return _PYTHON_BROTLI.compress(data)
    raise RuntimeError("brotli unavailable")


def _decompress_bounded(
    data: bytes, wbits: int, label: str, max_bytes: int = MAX_DECOMPRESSED_BYTES
) -> bytes:
    decomp = zlib.decompressobj(wbits)
    out = decomp.decompress(data, max_bytes + 1)
    if len(out) > max_bytes or decomp.unconsumed_tail:
        raise ValueError(f"{label} output exceeds cap")
    tail = decomp.flush()
    if len(out) + len(tail) > max_bytes:
        raise ValueError(f"{label} output exceeds cap")
    return out + tail


def clean_chat(name, text, fallback="观众"):
    clean_name = " ".join(str(name or "").split())[:48] or fallback
    clean_text = " ".join(str(text or "").split())[:512]
    return clean_name, clean_text


def _emit_danmaku_dicts(items, emit):
    for obj in items:
        if obj.get("msg_type") == "danmaku":
            name, text = clean_chat(obj.get("name"), obj.get("content"))
            if text:
                emit("msg", name=name, text=text)


def _emit_pairs(items, emit, fallback="观众"):
    for raw_name, raw_text in items:
        name, text = clean_chat(raw_name, raw_text, fallback=fallback)
        if text:
            emit("msg", name=name, text=text)


async def _serve_binary_ws(
    ws,
    *,
    heartbeat_bytes: bytes,
    heartbeat_interval: float,
    recv_timeout: float,
    on_binary,
    emit,
    is_active,
    label: str,
):
    import aiohttp

    async def heartbeat():
        while True:
            await asyncio.sleep(heartbeat_interval)
            if not is_active():
                return
            await ws.send_bytes(heartbeat_bytes)

    async def receive():
        if not is_active():
            return
        emit("chatStatus", text="")
        while is_active():
            try:
                msg = await asyncio.wait_for(ws.receive(), timeout=recv_timeout)
            except TimeoutError:
                raise ConnectionError(f"{label} heartbeat timeout") from None
            if msg.type == aiohttp.WSMsgType.BINARY:
                try:
                    await on_binary(msg.data)
                except Exception as error:
                    logger.debug("Dropped %s chat frame (%s)", label, type(error).__name__)
            elif msg.type in (
                aiohttp.WSMsgType.CLOSE,
                aiohttp.WSMsgType.CLOSED,
                aiohttp.WSMsgType.ERROR,
            ):
                raise ConnectionError(f"{label} socket closed")

    tasks = (asyncio.create_task(receive()), asyncio.create_task(heartbeat()))
    try:
        done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        for task in done:
            task.result()
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        with suppress(Exception):
            async with asyncio.timeout(2):
                await ws.close()


# ---------------------------------------------------------------------------
# Douyu STT binary WebSocket (TLSv1.2 compatibility for OpenSSL 3.5+)
# ---------------------------------------------------------------------------
def douyu_packet(text: str) -> bytes:
    body = text.encode("utf-8") + b"\x00"
    return struct.pack("<III", len(body) + 8, len(body) + 8, 689) + body


def douyu_ssl_context() -> ssl.SSLContext:
    """Compatibility SSL context for danmuproxy.douyu.com under OpenSSL 3.5+.

    danmuproxy.douyu.com negotiates TLSv1.2 with RSA key-exchange ciphers
    (e.g. AES256-GCM-SHA384) that OpenSSL 3.5+ rejects at default SECLEVEL=2.
    Certificate and hostname verification remain strictly enabled.
    """
    ctx = ssl.create_default_context()
    ctx.maximum_version = ssl.TLSVersion.TLSv1_2
    ctx.set_ciphers("DEFAULT:@SECLEVEL=1")
    return ctx


def _douyu_parse_stt(text: str) -> dict:
    props = {}
    for field in text.split("/"):
        key, sep, value = field.partition("@=")
        if sep:
            props[key] = value.replace("@S", "/").replace("@A", "@")
    return props


class DouyuChat:
    heartbeat = douyu_packet("type@=mrkl/")
    heartbeatInterval = 35

    @staticmethod
    def decode_msg(data: bytes, room_id: str = ""):
        result = []
        pos = 0
        total = len(data)
        while pos + 12 <= total:
            size = int.from_bytes(data[pos : pos + 4], "little") + 4
            if size < 13 or pos + size > total:
                break
            text = data[pos + 12 : pos + size - 1].decode("utf-8", "replace")
            pos += size
            props = _douyu_parse_stt(text)
            kind = props.get("type")
            pkt_rid = props.get("rid", "")
            if room_id and pkt_rid and pkt_rid != room_id:
                continue
            if kind == "chatmsg" and props.get("txt"):
                result.append(
                    {"msg_type": "danmaku", "name": props.get("nn") or "观众", "content": props["txt"]}
                )
            elif kind == "comm_chatmsg" and props.get("chatmsg"):
                nested = _douyu_parse_stt(props["chatmsg"])
                if nested.get("txt"):
                    result.append(
                        {
                            "msg_type": "danmaku",
                            "name": nested.get("nn") or "观众",
                            "content": nested["txt"],
                        }
                    )
        return result


async def _run_douyu(rid, hints, emit, is_active):
    import aiohttp

    real_rid = str(hints.get("douyu_rid") or "")
    if not real_rid:
        def _resolve():
            with metadata_session(6) as session:
                number, room = douyu_room(session, rid)
                offline = str(room.get("show_status") or "") in ("0", "2")
                return number, offline

        real_rid, offline = await asyncio.to_thread(_resolve)
        if offline:
            raise RoomOfflineError
        hints["douyu_rid"] = real_rid

    payloads = [
        douyu_packet(f"type@=loginreq/roomid@={real_rid}/"),
        douyu_packet(f"type@=joingroup/rid@={real_rid}/gid@=-9999/"),
    ]
    ssl_ctx = douyu_ssl_context()
    last_error = None
    async def on_binary(data):
        _emit_danmaku_dicts(DouyuChat.decode_msg(data, room_id=real_rid), emit)

    for port in DOUYU_PORTS:
        if not is_active():
            return
        endpoint = f"wss://danmuproxy.douyu.com:{port}/"
        conn = aiohttp.TCPConnector(family=socket.AF_INET, ssl=ssl_ctx, force_close=True)
        client = aiohttp.ClientSession(connector=conn)
        ws = None
        try:
            async with asyncio.timeout(7):
                ws = await client.ws_connect(endpoint, compress=0)
                for pkt in payloads:
                    await ws.send_bytes(pkt)
            await _serve_binary_ws(
                ws,
                heartbeat_bytes=DouyuChat.heartbeat,
                heartbeat_interval=DouyuChat.heartbeatInterval,
                recv_timeout=60,
                on_binary=on_binary,
                emit=emit,
                is_active=is_active,
                label="douyu",
            )
            return
        except Exception as error:
            last_error = error
        finally:
            if ws is not None and not ws.closed:
                with suppress(Exception):
                    async with asyncio.timeout(2):
                        await ws.close()
            with suppress(Exception):
                async with asyncio.timeout(2):
                    await client.close()
    raise last_error or ConnectionError("douyu chat failed")


# ---------------------------------------------------------------------------
# Huya Tars WebSocket (wraps huya_live.Huya)
# ---------------------------------------------------------------------------
async def _run_huya(url, emit, is_active):
    import aiohttp

    async with asyncio.timeout(10):
        endpoint, payloads = await Huya.get_ws_info(url)

    async def on_binary(data):
        _emit_danmaku_dicts(Huya.decode_msg(data), emit)

    async with aiohttp.ClientSession() as client:
        ws = None
        try:
            async with asyncio.timeout(10):
                ws = await client.ws_connect(endpoint, origin=BASE["hy"].rstrip("/"))
                for pkt in payloads:
                    await ws.send_bytes(pkt)
            await _serve_binary_ws(
                ws,
                heartbeat_bytes=Huya.heartbeat,
                heartbeat_interval=Huya.heartbeatInterval,
                recv_timeout=60,
                on_binary=on_binary,
                emit=emit,
                is_active=is_active,
                label="huya",
            )
        finally:
            if ws is not None and not ws.closed:
                with suppress(Exception):
                    async with asyncio.timeout(2):
                        await ws.close()


# ---------------------------------------------------------------------------
# Bilibili guest WebSocket (spi -> WBI getDanmuInfo -> broadcastlv / host_list)
# ---------------------------------------------------------------------------
def bili_wbi_sign(params: dict, img_key: str, sub_key: str, now: int | None = None) -> dict:
    raw = img_key + sub_key
    mixin = "".join(raw[i] for i in BILI_MIXIN_KEY_TAB)[:32]
    signed = {str(k): str(v) for k, v in params.items()}
    signed["wts"] = str(int(time.time()) if now is None else int(now))
    filtered = {
        k: "".join(ch for ch in v if ch not in "!'()*")
        for k, v in sorted(signed.items())
    }
    query = urllib.parse.urlencode(filtered, quote_via=urllib.parse.quote)
    signed["w_rid"] = hashlib.md5((query + mixin).encode("utf-8")).hexdigest()
    return signed


def bili_pack(body: bytes, op: int, ver: int = 1) -> bytes:
    return struct.pack("!IHHII", 16 + len(body), 16, ver, op, 1) + body


def bili_unpack_packets(data: bytes, depth: int = 0):
    if depth > MAX_BILI_NESTING:
        raise ValueError("bilibili packet nesting too deep")
    frames_out = []
    pos = 0
    total = len(data)
    count = 0
    while pos + 16 <= total:
        count += 1
        if count > MAX_BILI_PACKETS:
            raise ValueError("bilibili packet count cap exceeded")
        pkt_len, hdr_len, ver, op, _seq = struct.unpack("!IHHII", data[pos : pos + 16])
        if hdr_len < 16 or pkt_len < hdr_len or pos + pkt_len > total:
            break
        body = data[pos + hdr_len : pos + pkt_len]
        pos += pkt_len
        if op == 5 and ver == 2:
            frames_out.extend(
                bili_unpack_packets(_decompress_bounded(body, zlib.MAX_WBITS, "zlib"), depth + 1)
            )
        elif op == 5 and ver == 3:
            frames_out.extend(bili_unpack_packets(brotli_decompress(body), depth + 1))
        else:
            frames_out.append((op, body))
    return frames_out


def _bili_extract_name(packet: dict, metadata: list, legacy_name: str) -> str:
    def read_name(root):
        if isinstance(root, str) and root.lstrip().startswith("{"):
            with suppress(ValueError):
                root = json.loads(root)
        if not isinstance(root, dict):
            return ""
        user = root.get("user") if isinstance(root.get("user"), dict) else root
        base = user.get("base") if isinstance(user, dict) else None
        if not isinstance(base, dict):
            return ""
        name = str(base.get("name") or "").strip()
        if name:
            return name
        origin = base.get("origin_info")
        if isinstance(origin, dict):
            return str(origin.get("name") or "").strip()
        return ""

    candidates = []
    rich = metadata[15] if len(metadata) > 15 else None
    data = packet.get("data") if isinstance(packet.get("data"), dict) else None
    for candidate in (rich, packet.get("uinfo"), data.get("uinfo") if data else None):
        nm = read_name(candidate)
        if nm:
            candidates.append(nm)
    for nm in (*candidates, legacy_name):
        if nm and not BILI_MASK_RE.search(nm):
            return nm
    return candidates[0] if candidates else legacy_name


def bili_decode_event(body: bytes):
    """Parse one op=5 JSON body into (messages_list, optional_ack_dict)."""
    text = body.decode("utf-8", "replace").strip()
    if not text:
        return [], None
    obj = json.loads(text)
    if not isinstance(obj, dict):
        return [], None
    ack = None
    if obj.get("p_is_ack") is True and "p_msg_type" in obj:
        msg_id = str(obj.get("msg_id") or "").strip()
        cmd_raw = str(obj.get("cmd") or "").strip()
        with suppress(ValueError, TypeError):
            msg_type = int(obj["p_msg_type"])
            if msg_id and cmd_raw:
                ack = {"msg_id": msg_id, "cmd": cmd_raw, "p_msg_type": msg_type}
    cmd = str(obj.get("cmd") or "")
    messages = []
    if cmd.startswith("DANMU_MSG"):
        info = obj.get("info")
        if isinstance(info, list) and len(info) > 2:
            content = str(info[1] or "")
            meta = info[0] if isinstance(info[0], list) else []
            user_slot = info[2] if isinstance(info[2], list) else []
            legacy = str(user_slot[1]) if len(user_slot) > 1 else ""
            name = _bili_extract_name(obj, meta, legacy)
            if content.strip():
                messages.append((name, content))
    elif cmd == "SUPER_CHAT_MESSAGE":
        data = obj.get("data")
        if isinstance(data, dict):
            user_info = data.get("user_info") or {}
            name = str(user_info.get("uname") or "")
            content = str(data.get("message") or "")
            if content.strip():
                messages.append((name, content))
    return messages, ack


def _bili_discover_credentials(rid: str, hints: dict, force_refresh: bool = False, use_auth: bool = True):
    global _bili_buvid, _bili_wbi
    from auth_live import BILI_SPI, cookie_get, merge_set_cookies

    with metadata_session(8) as session:
        real_rid = str(hints.get("bili_rid") or "")
        if not real_rid:
            info = bili_room(session, rid)
            real_rid = str(info.get("room_id") or rid)
            hints["bili_rid"] = real_rid
        hdrs = {"User-Agent": BROWSER_UA, "Referer": BASE["bili"]}
        auth_cookie = str(hints.get("bili_cookie") or "").strip() if use_auth else ""
        b3 = cookie_get(auth_cookie, "buvid3") if auth_cookie else ""
        b4 = cookie_get(auth_cookie, "buvid4") if auth_cookie else ""
        if not b3:
            b3, b4 = _bili_buvid
            if force_refresh or not b3:
                spi = session.http.get(BILI_SPI, headers=hdrs, timeout=8).json()
                data = spi.get("data") or {}
                b3 = str(data.get("b_3") or "")
                b4 = str(data.get("b_4") or "")
                _bili_buvid = (b3, b4)
        extras = []
        if b3:
            extras.append(f"buvid3={b3}")
        if b4:
            extras.append(f"buvid4={b4}")
        cookie = merge_set_cookies(auth_cookie, extras) if auth_cookie else "; ".join(extras)
        if cookie:
            hdrs["Cookie"] = cookie

        uid = 0
        if auth_cookie:
            raw_uid = cookie_get(auth_cookie, "DedeUserID")
            if raw_uid.isdigit():
                uid = int(raw_uid)

        img_key, sub_key, fetched_at = _bili_wbi
        need_nav = force_refresh or not img_key or (time.monotonic() - fetched_at) > 21600 or (
            bool(auth_cookie) and uid == 0
        )
        if need_nav:
            nav = session.http.get(
                "https://api.bilibili.com/x/web-interface/nav", headers=hdrs, timeout=8
            ).json()
            nav_data = nav.get("data") or {}
            wbi = nav_data.get("wbi_img") or {}
            img_key = str(wbi["img_url"]).rsplit("/", 1)[-1].split(".")[0]
            sub_key = str(wbi["sub_url"]).rsplit("/", 1)[-1].split(".")[0]
            _bili_wbi = (img_key, sub_key, time.monotonic())
            if auth_cookie and uid == 0 and str(nav_data.get("mid") or "").isdigit():
                uid = int(nav_data["mid"])

        signed = bili_wbi_sign({"id": real_rid, "type": "0"}, img_key, sub_key)
        dm = session.http.get(
            BILI_API + "xlive/web-room/v1/index/getDanmuInfo",
            params=signed,
            headers=hdrs,
            timeout=8,
        ).json()
        if dm.get("code") != 0:
            raise ValueError(f"getDanmuInfo code={dm.get('code')}")
        data = dm.get("data") or {}
        token = str(data.get("token") or "")
        if not token:
            raise ValueError("empty bilibili danmaku token")
        endpoints = ["wss://broadcastlv.chat.bilibili.com/sub"]
        for item in data.get("host_list") or []:
            host = str((item or {}).get("host") or "").strip()
            if not host:
                continue
            port = int((item or {}).get("wss_port") or 443)
            ep = f"wss://{host}{'' if port == 443 else f':{port}'}/sub"
            if ep not in endpoints:
                endpoints.append(ep)
        return int(real_rid), uid, token, b3, cookie, endpoints


async def _run_bilibili(rid, hints, emit, is_active, force_refresh=False):
    import aiohttp

    has_auth = bool(str(hints.get("bili_cookie") or "").strip())
    # If an authenticated handshake fails (e.g. expired cookie), fall back to guest chat automatically.
    auth_modes = (True, False) if has_auth else (False,)
    last_error = None
    for use_auth in auth_modes:
        if not is_active():
            return
        try:
            real_rid, uid, token, buvid3, cookie, endpoints = await asyncio.to_thread(
                _bili_discover_credentials, rid, hints, force_refresh, use_auth
            )
        except Exception as error:
            last_error = error
            continue
        ws_headers = {
            "User-Agent": BROWSER_UA,
            "Origin": BASE["bili"].rstrip("/"),
            "Referer": f"{BASE['bili']}{real_rid}",
        }
        if cookie:
            ws_headers["Cookie"] = cookie

        protover = 3 if has_brotli() else 2
        join_payload = json.dumps(
            {
                "uid": uid,
                "roomid": real_rid,
                "protover": protover,
                "buvid": buvid3,
                "support_ack": True,
                "queue_uuid": secrets.token_hex(4),
                "scene": "room",
                "platform": "web",
                "type": 2,
                "key": token,
            },
            separators=(",", ":"),
        ).encode("utf-8")

        hb_packet = bili_pack(b"", 2, 1)
        for endpoint in endpoints:
            if not is_active():
                return
            async with aiohttp.ClientSession() as client:
                ws = None
                try:
                    async with asyncio.timeout(9):
                        ws = await client.ws_connect(endpoint, headers=ws_headers)
                        await ws.send_bytes(bili_pack(join_payload, 7, 1))

                    # Wait for op=8 auth ack before declaring connected.
                    authed = False
                    auth_deadline = time.monotonic() + 8
                    while not authed and is_active():
                        remaining = auth_deadline - time.monotonic()
                        if remaining <= 0:
                            raise TimeoutError("bilibili auth timeout")
                        msg = await asyncio.wait_for(ws.receive(), timeout=remaining)
                        if msg.type == aiohttp.WSMsgType.BINARY:
                            for op, body in bili_unpack_packets(msg.data):
                                if op == 8:
                                    ack = json.loads(body.decode("utf-8", "replace") or "{}")
                                    if int(ack.get("code", -1)) != 0:
                                        raise PermissionError(f"bilibili auth code={ack.get('code')}")
                                    authed = True
                                    break
                        elif msg.type in (
                            aiohttp.WSMsgType.CLOSE,
                            aiohttp.WSMsgType.CLOSED,
                            aiohttp.WSMsgType.ERROR,
                        ):
                            raise ConnectionError("bilibili closed during auth")

                    if not is_active():
                        return
                    await ws.send_bytes(hb_packet)

                    async def on_binary(data, socket_ref=ws):
                        for op, body in bili_unpack_packets(data):
                            if op != 5:
                                continue
                            try:
                                items, ack_obj = bili_decode_event(body)
                            except Exception as error:
                                logger.debug("Dropped bili chat json (%s)", type(error).__name__)
                                continue
                            if ack_obj is not None:
                                with suppress(Exception):
                                    await socket_ref.send_bytes(
                                        bili_pack(
                                            json.dumps(ack_obj, separators=(",", ":")).encode("utf-8"),
                                            24,
                                            1,
                                        )
                                    )
                            _emit_pairs(items, emit)

                    await _serve_binary_ws(
                        ws,
                        heartbeat_bytes=hb_packet,
                        heartbeat_interval=30,
                        recv_timeout=65,
                        on_binary=on_binary,
                        emit=emit,
                        is_active=is_active,
                        label="bili",
                    )
                    return
                except Exception as error:
                    last_error = error
                finally:
                    if ws is not None and not ws.closed:
                        with suppress(Exception):
                            async with asyncio.timeout(2):
                                await ws.close()
    raise last_error or ConnectionError("bilibili chat failed")


# ---------------------------------------------------------------------------
# Kuaishou anonymous mobile incremental feed (/wap/live/feed)
# ---------------------------------------------------------------------------
def ks_parse_feed_payload(raw):
    """Unwrap possibly double-JSON-encoded /wap/live/feed payload.

    Returns (cursor, pull_seconds, messages) where each message is
    (dedup_key, author_name, content).
    """
    payload = raw
    for _ in range(3):
        if isinstance(payload, str):
            payload = json.loads(payload)
        else:
            break
    if isinstance(payload, dict) and isinstance(payload.get("data"), dict):
        payload = payload["data"]
    if not isinstance(payload, dict):
        raise ValueError("kuaishou feed invalid shape")
    result = payload.get("result")
    try:
        result_code = int(result)
    except (TypeError, ValueError):
        result_code = -1
    if result_code != 1:
        raise ValueError(f"kuaishou feed result={result_code}")
    cursor = str(payload.get("cursor") or "")
    try:
        pull_seconds = int(payload.get("pullCycleSeconds") or 3)
    except (TypeError, ValueError):
        pull_seconds = 3
    pull_seconds = max(1, min(pull_seconds, 10))
    messages = []
    for feed in payload.get("liveStreamFeeds") or []:
        if not isinstance(feed, dict):
            continue
        if str(feed.get("type") or "").lower() != "comment":
            continue
        content = str(feed.get("content") or "").strip()
        if not content:
            continue
        author = feed.get("author") if isinstance(feed.get("author"), dict) else {}
        user_name = str(author.get("userName") or "").strip() or "快手用户"
        user_id = str(author.get("userId") or "")
        raw_id = str(feed.get("id") or "").strip()
        ts = str(feed.get("time") or "")
        key = raw_id or hashlib.sha1(f"{ts}\0{user_id}\0{content}".encode("utf-8")).hexdigest()
        messages.append((key, user_name, content))
    return cursor, pull_seconds, messages


def _ks_resolve_stream_id(rid: str, hints: dict, force_refresh: bool = False) -> str:
    if not force_refresh:
        cached = str(hints.get("ks_stream_id") or "")
        if cached:
            return cached
    with metadata_session(8) as session:
        status, stream, _owner = ks_room(session, rid)
        if status == "offline":
            raise RoomOfflineError
        stream_id = str((stream or {}).get("id") or "")
        if not stream_id:
            raise ValueError("kuaishou liveStreamId missing")
        hints["ks_stream_id"] = stream_id
        return stream_id


async def _run_kuaishou(rid, hints, emit, is_active, force_refresh=False):
    import aiohttp

    stream_id = await asyncio.to_thread(_ks_resolve_stream_id, rid, hints, force_refresh)
    headers = {
        "User-Agent": KS_MOBILE_UA,
        "Accept": "application/json, text/plain, */*",
        "Referer": "https://livev.m.chenzhongtech.com/",
    }
    cursor = ""
    seen = deque(maxlen=300)
    connected = False
    consecutive_errors = 0

    async with aiohttp.ClientSession(headers=headers) as client:
        while is_active():
            params = {"liveStreamId": stream_id}
            if cursor:
                params["cursor"] = cursor
            batch = None
            last_error = None
            for endpoint in KS_FEED_URLS:
                if not is_active():
                    return
                try:
                    async with asyncio.timeout(10):
                        async with client.get(endpoint, params=params) as resp:
                            if resp.status != 200:
                                raise ValueError(f"http {resp.status}")
                            body = await resp.text()
                    batch = ks_parse_feed_payload(body)
                    break
                except Exception as error:
                    last_error = error
            if batch is None:
                consecutive_errors += 1
                if not connected or consecutive_errors >= 3:
                    # Force liveStreamId refresh on next outer retry.
                    hints.pop("ks_stream_id", None)
                    raise last_error or ConnectionError("kuaishou feed failed")
                await asyncio.sleep(min(2 * consecutive_errors, 6))
                continue

            consecutive_errors = 0
            new_cursor, pull_seconds, items = batch
            if new_cursor:
                cursor = new_cursor
            if not connected:
                connected = True
                emit("chatStatus", text="")
            for key, raw_name, raw_text in items:
                if key in seen:
                    continue
                seen.append(key)
                name, text = clean_chat(raw_name, raw_text, fallback="快手用户")
                if text:
                    emit("msg", name=name, text=text)
            await asyncio.sleep(pull_seconds)


# ---------------------------------------------------------------------------
# Douyin guest WebSocket (pure-Python X-Bogus + minimal Protobuf wire codec)
# ---------------------------------------------------------------------------
def _rc4_crypt(key: int, data: bytearray):
    s = list(range(256))
    j = 0
    for i in range(256):
        j = (j + s[i] + key) & 0xFF
        s[i], s[j] = s[j], s[i]
    ii = j = 0
    for k in range(len(data)):
        ii = (ii + 1) & 0xFF
        j = (j + s[ii]) & 0xFF
        s[ii], s[j] = s[j], s[ii]
        data[k] ^= s[(s[ii] + s[j]) & 0xFF]


def douyin_xbogus(ms_stub_hex: str, counter: int = 1, rand1: int | None = None, rand2: int | None = None) -> str:
    if len(ms_stub_hex) != 32:
        raise ValueError("ms_stub must be 32-char md5 hex")
    r1 = secrets.randbelow(256) if rand1 is None else (rand1 & 0xFF)
    r2 = secrets.randbelow(255) if rand2 is None else (rand2 % 255)
    header = 0x40 | (r1 & 0x1F)
    digest = hashlib.md5(bytes.fromhex(ms_stub_hex)).digest()
    payload = bytearray([counter & 0x3F, 0, 1, 0x0E, 0x45, 0x3F, digest[14], digest[15], r2, 0])
    checksum = 0
    for i in range(9):
        checksum ^= payload[i]
    payload[9] = checksum
    _rc4_crypt(r2, payload)
    final_data = bytes([header, r2]) + bytes(payload)
    out = []
    for i in range(0, len(final_data), 3):
        b0, b1, b2 = final_data[i], final_data[i + 1], final_data[i + 2]
        out.append(XBOGUS_ALPHABET[(b0 >> 2) & 0x3F])
        out.append(XBOGUS_ALPHABET[((b0 << 4) | (b1 >> 4)) & 0x3F])
        out.append(XBOGUS_ALPHABET[((b1 << 2) | (b2 >> 6)) & 0x3F])
        out.append(XBOGUS_ALPHABET[b2 & 0x3F])
    return "".join(out)


def douyin_signature(room_id: str, user_unique_id: str) -> str:
    params = (
        ("live_id", "1"),
        ("aid", "6383"),
        ("version_code", DY_VERSION_CODE),
        ("webcast_sdk_version", DY_SDK_VERSION),
        ("room_id", room_id),
        ("sub_room_id", ""),
        ("sub_channel_id", ""),
        ("did_rule", "3"),
        ("user_unique_id", user_unique_id),
        ("device_platform", "web"),
        ("device_type", ""),
        ("ac", ""),
        ("identity", "audience"),
    )
    stub = hashlib.md5(",".join(f"{k}={v}" for k, v in params).encode("utf-8")).hexdigest()
    return douyin_xbogus(stub, 1)


def _pb_varint(val: int) -> bytes:
    out = bytearray()
    while True:
        byte = val & 0x7F
        val >>= 7
        if val:
            out.append(byte | 0x80)
        else:
            out.append(byte)
            return bytes(out)


def _pb_field_varint(field_no: int, val: int) -> bytes:
    return _pb_varint((field_no << 3) | 0) + _pb_varint(val)


def _pb_field_bytes(field_no: int, val: bytes) -> bytes:
    return _pb_varint((field_no << 3) | 2) + _pb_varint(len(val)) + val


def _pb_read_varint(data: bytes, pos: int, total: int):
    val = 0
    shift = 0
    while pos < total:
        byte = data[pos]
        pos += 1
        val |= (byte & 0x7F) << shift
        if not (byte & 0x80):
            return val, pos
        shift += 7
        if shift > 63:
            return None
    return None


def _pb_iter(data: bytes):
    pos = 0
    total = len(data)
    while pos < total:
        parsed = _pb_read_varint(data, pos, total)
        if parsed is None:
            return
        tag, pos = parsed
        field_no = tag >> 3
        wire = tag & 7
        if wire == 0:
            parsed = _pb_read_varint(data, pos, total)
            if parsed is None:
                return
            val, pos = parsed
            yield field_no, wire, val
        elif wire == 1:
            if pos + 8 > total:
                return
            yield field_no, wire, data[pos : pos + 8]
            pos += 8
        elif wire == 2:
            parsed = _pb_read_varint(data, pos, total)
            if parsed is None:
                return
            length, pos = parsed
            if pos + length > total:
                return
            yield field_no, wire, data[pos : pos + length]
            pos += length
        elif wire == 5:
            if pos + 4 > total:
                return
            yield field_no, wire, data[pos : pos + 4]
            pos += 4
        else:
            return


def douyin_encode_pushframe(payload_type: str, log_id: int = 0, payload: bytes = b"") -> bytes:
    buf = bytearray()
    if log_id:
        buf += _pb_field_varint(2, log_id)
    if payload_type:
        buf += _pb_field_bytes(7, payload_type.encode("utf-8"))
    if payload:
        buf += _pb_field_bytes(8, payload)
    return bytes(buf)


def douyin_decode_pushframe(data: bytes, expected_room_id: str = ""):
    """Decode one PushFrame -> (messages, ack_packet_or_None)."""
    log_id = 0
    encoding = ""
    payload = b""
    for fno, wire, val in _pb_iter(data):
        if fno == 2 and wire == 0:
            log_id = val
        elif fno == 6 and wire == 2:
            encoding = val.decode("utf-8", "replace")
        elif fno == 8 and wire == 2:
            payload = val
    if not payload:
        return [], None
    if encoding.lower() == "gzip" or payload[:2] == b"\x1f\x8b":
        payload = _decompress_bounded(payload, 16 + zlib.MAX_WBITS, "gzip")

    internal_ext = ""
    need_ack = False
    raw_messages = []
    for fno, wire, val in _pb_iter(payload):
        if fno == 1 and wire == 2:
            method = ""
            mpayload = b""
            for mfno, mwire, mval in _pb_iter(val):
                if mfno == 1 and mwire == 2:
                    method = mval.decode("utf-8", "replace")
                elif mfno == 2 and mwire == 2:
                    mpayload = mval
            if method == "WebcastChatMessage" and mpayload:
                raw_messages.append(mpayload)
        elif fno == 5 and wire == 2:
            internal_ext = val.decode("utf-8", "replace")
        elif fno == 9 and wire == 0:
            need_ack = bool(val)

    ack = douyin_encode_pushframe("ack", log_id, internal_ext.encode("utf-8")) if need_ack else None
    chats = []
    for mpayload in raw_messages:
        common_rid = ""
        nick = ""
        content = ""
        for fno, wire, val in _pb_iter(mpayload):
            if fno == 1 and wire == 2:
                for cfno, cwire, cval in _pb_iter(val):
                    if cfno == 3 and cwire == 0 and cval:
                        common_rid = str(cval)
            elif fno == 2 and wire == 2:
                for ufno, uwire, uval in _pb_iter(val):
                    if ufno == 3 and uwire == 2:
                        nick = uval.decode("utf-8", "replace")
            elif fno == 3 and wire == 2:
                content = val.decode("utf-8", "replace")
        if expected_room_id and common_rid and common_rid != expected_room_id:
            continue
        if content.strip():
            chats.append((nick or "观众", content))
    return chats, ack


def _douyin_user_id() -> str:
    global _dy_user_unique_id
    if not _dy_user_unique_id:
        _dy_user_unique_id = (
            "7" + str(3 + secrets.randbelow(7)) + "".join(str(secrets.randbelow(10)) for _ in range(17))
        )
    return _dy_user_unique_id


def _douyin_discover_room(rid: str, legacy: str, hints: dict, force_refresh: bool = False):
    room_id = "" if force_refresh else str(hints.get("dy_room_id") or "")
    if not room_id and re.fullmatch(r"[0-9]{19}", legacy or ""):
        room_id = legacy
    ttwid = "" if force_refresh else str(hints.get("dy_ttwid") or "")

    if room_id and ttwid:
        return room_id, ttwid

    from quality import douyin_status, frames

    headers = {"User-Agent": DY_UA, "Referer": BASE["dy"].rstrip("/")}
    with metadata_session(10) as session:
        if not ttwid:
            session.http.get(f"{BASE['dy']}?from_nav=1", headers=headers, timeout=8)
            ttwid = str(session.http.cookies.get("ttwid") or "")
        if not room_id and rid:
            html = session.http.get(f"{BASE['dy']}{rid}", headers=headers, timeout=10).text
            if not ttwid:
                ttwid = str(session.http.cookies.get("ttwid") or "")
            room = frames(html).get("room") or {}
            room_id = str(room.get("id_str") or "")
            if not room_id and douyin_status(html) == "offline":
                raise RoomOfflineError
        if not room_id or not ttwid:
            raise ValueError("douyin room_id or ttwid missing")
        hints["dy_room_id"] = room_id
        hints["dy_ttwid"] = ttwid
        return room_id, ttwid


async def _run_douyin(rid, legacy, hints, emit, is_active, force_refresh=False):
    import aiohttp

    room_id, ttwid = await asyncio.to_thread(_douyin_discover_room, rid, legacy, hints, force_refresh)
    user_id = _douyin_user_id()
    signature = douyin_signature(room_id, user_id)
    ts = int(time.time() * 1000)
    query = urllib.parse.urlencode(
        {
            "app_name": "douyin_web",
            "version_code": DY_VERSION_CODE,
            "webcast_sdk_version": DY_SDK_VERSION,
            "update_version_code": DY_SDK_VERSION,
            "compress": "gzip",
            "cursor": f"h-1_t-{ts}_r-1_d-1_u-1",
            "host": BASE["dy"].rstrip("/"),
            "aid": "6383",
            "live_id": "1",
            "did_rule": "3",
            "debug": "false",
            "maxCacheMessageNumber": "20",
            "endpoint": "live_pc",
            "support_wrds": "1",
            "im_path": "/webcast/im/fetch/",
            "user_unique_id": user_id,
            "device_platform": "web",
            "cookie_enabled": "true",
            "screen_width": "1920",
            "screen_height": "1080",
            "browser_language": "zh-CN",
            "browser_platform": "Win32",
            "browser_name": "Mozilla",
            "browser_version": DY_UA.removeprefix("Mozilla/"),
            "browser_online": "true",
            "tz_name": "Asia/Shanghai",
            "identity": "audience",
            "room_id": room_id,
            "need_persist_msg_count": "15",
            "heartbeatDuration": "0",
            "signature": signature,
        }
    )
    ws_headers = {
        "User-Agent": DY_UA,
        "Cookie": f"ttwid={ttwid}",
        "Origin": BASE["dy"].rstrip("/"),
        "Referer": f"{BASE['dy']}{rid}" if rid else BASE["dy"],
    }
    hb_packet = douyin_encode_pushframe("hb")

    last_error = None
    for host in DY_WS_HOSTS:
        if not is_active():
            return
        endpoint = f"wss://{host}/webcast/im/push/v2/?{query}"
        async with aiohttp.ClientSession() as client:
            ws = None
            try:
                async with asyncio.timeout(10):
                    ws = await client.ws_connect(endpoint, headers=ws_headers)
                    await ws.send_bytes(hb_packet)

                async def on_binary(data, socket_ref=ws):
                    items, ack = douyin_decode_pushframe(data, expected_room_id=room_id)
                    if ack is not None:
                        with suppress(Exception):
                            await socket_ref.send_bytes(ack)
                    _emit_pairs(items, emit)

                await _serve_binary_ws(
                    ws,
                    heartbeat_bytes=hb_packet,
                    heartbeat_interval=10,
                    recv_timeout=45,
                    on_binary=on_binary,
                    emit=emit,
                    is_active=is_active,
                    label="douyin",
                )
                return
            except Exception as error:
                last_error = error
            finally:
                if ws is not None and not ws.closed:
                    with suppress(Exception):
                        async with asyncio.timeout(2):
                            await ws.close()
    raise last_error or ConnectionError("douyin chat failed")


# ---------------------------------------------------------------------------
# Unified session runner with bounded automatic backoff reconnection
# ---------------------------------------------------------------------------
async def run_guest_chat(site, rid, url, legacy, hints, hints_ready, send, is_active):
    """Run guest chat for any of the five platforms until cancelled or retries exhausted."""
    # Briefly reuse room metadata already being fetched by stream resolution to avoid duplicate requests.
    if site in ("ks", "dy", "douyu", "bili") and hints_ready is not None and not hints_ready.is_set():
        has_prefill = (
            (site == "ks" and bool(hints.get("ks_stream_id")))
            or (site == "dy" and bool(hints.get("dy_room_id") or re.fullmatch(r"[0-9]{19}", legacy or "")))
        )
        if not has_prefill:
            await asyncio.to_thread(hints_ready.wait, 3.5)

    backoffs = (1.5, 3.0, 6.0, 12.0, 20.0)
    attempt = 0

    while is_active():
        connected_at = 0.0

        def emit(kind, **fields):
            nonlocal connected_at
            if not is_active():
                return
            if kind == "chatStatus" and fields.get("text") == "":
                connected_at = time.monotonic()
            send(kind, **fields)

        force_refresh = attempt > 0
        try:
            if site == "hy":
                await _run_huya(url, emit, is_active)
            elif site == "douyu":
                await _run_douyu(rid, hints, emit, is_active)
            elif site == "bili":
                await _run_bilibili(rid, hints, emit, is_active, force_refresh=force_refresh)
            elif site == "ks":
                await _run_kuaishou(rid, hints, emit, is_active, force_refresh=force_refresh)
            elif site == "dy":
                await _run_douyin(rid, legacy, hints, emit, is_active, force_refresh=force_refresh)
            else:
                raise ValueError(f"unsupported chat site: {site}")
            return
        except RoomOfflineError:
            if is_active():
                send("chatStatus", text="主播当前未开播")
            return
        except asyncio.CancelledError:
            raise
        except Exception as error:
            logger.debug("%s chat disconnected (%s)", site, type(error).__name__)
            if not is_active():
                return
            # A connection that stayed healthy for >=12s gets a fresh retry budget.
            if connected_at and (time.monotonic() - connected_at) >= 12.0:
                attempt = 0
            if attempt >= len(backoffs):
                send("chatError")
                return
            delay = backoffs[attempt]
            attempt += 1
            if connected_at:
                send("chatStatus", text="聊天连接中断，正在自动重连…")
            await asyncio.sleep(delay)
