"""Public guest room metadata, quality lists and streams for the additional platforms."""

import hashlib
import html
import json
import os
import re
import time
from contextlib import contextmanager, suppress
from email.utils import parsedate_to_datetime
from urllib.parse import urlsplit

from room_links import BASE, KS_HOSTS, KS_ROOT

BROWSER_UA = (
    "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) "
    "AppleWebKit/537.36 (KHTML, like Gecko) "
    "Chrome/128.0.0.0 Safari/537.36"
)
MOBILE_UA = (
    "Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) "
    "AppleWebKit/605.1.15 (KHTML, like Gecko) "
    "Version/16.0 Mobile/15E148 Safari/604.1"
)
BILI_API = "https://api.live.bilibili.com/"
BILI_HEADERS = {"Referer": BASE["bili"]}
DOUYU_ENC = "https://www.douyu.com/wgapi/livenc/liveweb/websec/getEncryption"
DOUYU_PLAY = "https://www.douyu.com/lapi/live/getH5PlayV1/"
KS_HEADERS = {"Referer": KS_ROOT, "User-Agent": BROWSER_UA}
KS_LOG_URL = (
    "https://log-sdk.ksapisrv.com/rest/wd/common/log/collect/misc2"
    "?v=3.9.49&kpn=KS_GAME_LIVE_PC"
)
DOUYU_DEFAULT_NAMES = (
    ("0", "原画"),
    ("8", "蓝光8M"),
    ("4", "蓝光4M"),
    ("3", "超清"),
    ("2", "高清"),
    ("1", "流畅"),
)
BILI_DEFAULT_NAMES = (
    ("30000", "杜比"),
    ("25000", "真彩HDR"),
    ("20000", "4K"),
    ("15000", "2K"),
    ("10000", "原画"),
    ("400", "蓝光"),
    ("250", "超清"),
    ("150", "高清"),
    ("80", "流畅"),
)


@contextmanager
def metadata_session(timeout):
    """Short-lived requests only. Playback streams retain their own session."""
    from streamlink import Streamlink

    session = Streamlink({"http-timeout": timeout}, plugins_builtin=False)
    try:
        yield session
    finally:
        session.http.close()


def bili_room(session, rid):
    return session.http.get(
        BILI_API + "room/v1/Room/room_init", params={"id": rid}, headers=BILI_HEADERS
    ).json()["data"]


def _bili_room_metadata(session, rid):
    # The response is keyed by the long room ID even when the input is a short ID.
    with suppress(Exception):
        rooms = session.http.get(
            BILI_API + "xlive/web-room/v1/index/getRoomBaseInfo",
            params={"req_biz": "web_room_componet", "room_ids": rid},
            headers=BILI_HEADERS,
            timeout=4,
        ).json()["data"]["by_room_ids"]
        for room_id, room in rooms.items():
            if str(rid) in (room_id, str(room.get("short_id") or "")):
                return room

    # Keep the original title, chat room ID and playback status if the lookup fails.
    return session.http.get(
        BILI_API + "room/v1/Room/get_info", params={"room_id": rid}, headers=BILI_HEADERS, timeout=4
    ).json()["data"]


def douyu_mobile_rid(page):
    """Extract the real numeric room_id from m.douyu.com's vike_pageContext."""
    match = re.search(
        r'<script[^>]*\bid=["\']vike_pageContext["\'][^>]*>(.*?)</script>',
        page,
        re.DOTALL | re.IGNORECASE,
    )
    if not match:
        return ""
    try:
        payload = json.loads(match[1])
        room = payload["pageProps"]["room"]["roomInfo"]["roomInfo"]
    except (ValueError, KeyError, TypeError):
        return ""
    number = str(room.get("rid") or "")
    return number if number.isdigit() else ""


def _douyu_betard(session, rid):
    room = session.http.get(
        BASE["douyu"] + "betard/" + rid,
        headers={"Referer": BASE["douyu"] + rid, "User-Agent": BROWSER_UA},
    ).json()["room"]
    number = str(room.get("room_id") or "")
    if not number.isdigit():
        raise ValueError
    return number, room


def douyu_room(session, rid):
    try:
        return _douyu_betard(session, rid)
    except Exception:
        pass
    # Vanity short IDs and alphabetic aliases return HTML or 403 on betard.
    page = session.http.get("https://m.douyu.com/" + rid, headers={"User-Agent": MOBILE_UA}).text
    real_id = douyu_mobile_rid(page)
    if not real_id:
        raise ValueError
    return _douyu_betard(session, real_id)


def douyu_auth(rid, ts, enc):
    secret = str(enc["rand_str"])
    key = str(enc["key"])
    rounds = int(enc["enc_time"])
    if not secret or not key or not 0 < rounds <= 16:
        raise ValueError
    for _ in range(rounds):
        secret = hashlib.md5((secret + key).encode("utf-8")).hexdigest()
    suffix = "" if int(enc.get("is_special") or 0) == 1 else f"{rid}{ts}"
    return hashlib.md5((secret + key + suffix).encode("utf-8")).hexdigest()


def douyu_play_url(data):
    live = html.unescape(str(data.get("rtmp_live") or "").strip())
    if live.startswith(("https://", "http://")):
        url = live
    else:
        url = ""
        for base_key in ("rtmp_url", "flv_url"):
            base = html.unescape(str(data.get(base_key) or "").strip())
            if base and live:
                candidate = base.rstrip("/") + "/" + live.lstrip("/")
                if candidate.startswith(("https://", "http://")):
                    url = candidate
                    break
        if not url:
            for key in ("player_1", "stream_url", "url"):
                candidate = html.unescape(str(data.get(key) or "").strip())
                if candidate.startswith(("https://", "http://")):
                    url = candidate
                    break
    if not url:
        raise ValueError
    if "expire=300" in url and "fcdn=ws" in url and "expire=0" not in url:
        url += "&expire=0"
    return url


def parse_js_object(text, start):
    """Parse a JS object literal starting at '{', converting bare undefined to null."""
    pos = text.find("{", start)
    if pos < 0:
        raise ValueError
    depth = 0
    in_str = False
    escaped = False
    out = []
    length = len(text)
    while pos < length:
        ch = text[pos]
        if in_str:
            out.append(ch)
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_str = False
            pos += 1
            continue
        if ch == '"':
            in_str = True
            out.append(ch)
            pos += 1
            continue
        if ch == "{":
            depth += 1
            out.append(ch)
            pos += 1
            continue
        if ch == "}":
            depth -= 1
            out.append(ch)
            pos += 1
            if depth == 0:
                return json.loads("".join(out))
            continue
        if ch == "u" and text.startswith("undefined", pos):
            prev_ch = text[pos - 1] if pos > 0 else " "
            next_ch = text[pos + 9] if pos + 9 < length else " "
            if not (prev_ch.isalnum() or prev_ch in "_$") and not (
                next_ch.isalnum() or next_ch in "_$"
            ):
                out.append("null")
                pos += 9
                continue
        out.append(ch)
        pos += 1
    raise ValueError


def ks_page_headers(referer=KS_ROOT):
    return {
        "User-Agent": BROWSER_UA,
        "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.7",
        "Referer": referer,
    }


def ks_page(session, path):
    page = session.http.get(KS_ROOT + path, headers=ks_page_headers()).text
    state = re.search(r"__INITIAL_STATE__\s*=\s*", page)
    if not state:
        raise ValueError
    return parse_js_object(page, state.end())


def ks_is_media_url(url):
    if not isinstance(url, str):
        return False
    if url.startswith("//"):
        url = "https:" + url
    parts = urlsplit(url)
    host = (parts.hostname or "").lower()
    if parts.scheme not in ("https", "http") or not host or host in KS_HOSTS:
        return False
    return True


def ks_register_did(session):
    cookies = getattr(session.http, "cookies", None)
    did = cookies.get("did") if cookies is not None else None
    if not did:
        return False
    payload = {
        "common": {
            "identity_package": {"device_id": did, "global_id": ""},
            "app_package": {
                "language": "zh-CN",
                "platform": 10,
                "container": "WEB",
                "product_name": "KS_GAME_LIVE_PC",
            },
            "device_package": {"os_version": "NT 6.1", "model": "Windows", "ua": BROWSER_UA},
            "need_encrypt": "false",
            "network_package": {"type": 3},
            "h5_extra_attr": (
                '{"sdk_name":"webLogger","sdk_version":"3.9.49",'
                '"domain":"https://live.kuaishou.com"}'
            ),
            "global_attr": "{}",
        },
        "logs": [
            {
                "client_timestamp": int(time.time() * 1000),
                "client_increment_id": 1000 + (int.from_bytes(os.urandom(2), "big") % 8999),
                "session_id": "1eb20f88-51ac-4ecf-8dc3-ace5aefcae4f",
                "time_zone": "GMT+08:00",
                "event_package": {
                    "task_event": {
                        "type": 1,
                        "status": 0,
                        "operation_type": 1,
                        "operation_direction": 0,
                        "session_id": "1eb20f88-51ac-4ecf-8dc3-ace5aefcae4f",
                        "url_package": {"page": "GAME_DETAL_PAGE", "page_type": 2},
                        "element_package": {},
                    }
                },
            }
        ],
    }
    with suppress(Exception):
        session.http.post(
            KS_LOG_URL,
            json=payload,
            headers={"User-Agent": BROWSER_UA, "Content-Type": "application/json"},
            timeout=4,
        )
        return True
    return False


def ks_directory(session):
    # A deliberate visit to the public live homepage. Never select a room automatically.
    listing = {}
    for item in ks_page(session, "")["home"]["homeLiveStream"]:
        owner = item.get("author") or {}
        code = str(owner.get("id") or "")
        if (
            re.fullmatch(r"[A-Za-z0-9_-]{1,64}", code)
            and item.get("type") == "live"
            and item.get("playUrls")
        ):
            listing[code] = item
    return listing


def _ks_parse_page(session, rid):
    entry = ks_page(session, "u/" + rid)["liveroom"]["playList"][0]
    if entry.get("errorType"):
        return "error", {}, {}
    owner = entry.get("author") or {}
    if str(owner.get("id", "")) == rid:
        if entry.get("isLiving") and entry.get("liveStream"):
            return "live", entry["liveStream"], owner
        if entry.get("isLiving") is False:
            return "offline", {}, owner
    return "unknown", {}, owner


def _ks_parse_detail(session, rid):
    headers = {
        "Referer": BASE["ks"] + rid,
        "User-Agent": BROWSER_UA,
        "Accept": "application/json, text/plain, */*",
    }
    detail = session.http.get(
        KS_ROOT + "live_api/liveroom/livedetail", params={"principalId": rid}, headers=headers
    ).json()
    item = detail.get("data") or detail
    stream = item.get("liveStream") or {}
    author = item.get("author") or {}
    if item.get("result") == 1 and str(author.get("id") or rid) == rid:
        if author.get("living") is False:
            return "offline", {}, author
        if stream.get("playUrls") or ks_is_media_url(stream.get("url")):
            return "live", stream, author
    return "unknown", {}, author


def ks_room(session, rid):
    author = {}
    page_err = False
    with suppress(Exception):
        status, stream, owner = _ks_parse_page(session, rid)
        if status in ("live", "offline"):
            return status, stream, owner
        page_err = status == "error"
        if owner:
            author = owner
    with suppress(Exception):
        status, stream, owner = _ks_parse_detail(session, rid)
        if status in ("live", "offline"):
            return status, stream, owner
        if owner and not author:
            author = owner
    if page_err and ks_register_did(session):
        with suppress(Exception):
            status, stream, owner = _ks_parse_page(session, rid)
            if status in ("live", "offline"):
                return status, stream, owner
    return "unknown", {}, author


def check_extra(site, rid, session, *, with_author=False):
    if site == "douyu":
        _, room = douyu_room(session, rid)
        author = room.get("nickname") or room.get("owner_name")
        if str(room.get("show_status")) == "1":
            state = "replay" if str(room.get("videoLoop")) == "1" else "live"
        else:
            state = "offline" if str(room.get("show_status")) in ("0", "2") else "unknown"
    elif site == "bili":
        room = _bili_room_metadata(session, rid) if with_author else bili_room(session, rid)
        state = {0: "offline", 1: "live", 2: "replay"}.get(room.get("live_status"), "unknown")
        author = room.get("uname")
    else:
        state, _, owner = ks_room(session, rid)
        author = owner.get("name") if str(owner.get("id") or rid) == rid else ""
    return (state, author) if with_author else state


def media(session, url, headers, hls=False):
    from streamlink.stream.hls import HLSStream
    from streamlink.stream.http import HTTPStream

    if url.startswith("//"):
        url = "https:" + url
    parts = urlsplit(url)
    if not parts.hostname or parts.scheme not in ("https", "http"):
        raise ValueError
    cls = HLSStream if hls or ".m3u8" in parts.path.lower() else HTTPStream
    return cls(session, url, headers=headers)


def _ks_reps(descriptor):
    if not isinstance(descriptor, dict):
        return []
    aset = descriptor.get("adaptationSet")
    reps = aset.get("representation") if isinstance(aset, dict) else descriptor.get("representation")
    return reps if isinstance(reps, list) else []


def ks_tracks(play_urls):
    """Collect playable Kuaishou tracks across dict/list shapes, AVC before HEVC."""
    descriptors = play_urls if isinstance(play_urls, list) else [play_urls]
    tracks = []
    for desc in descriptors:
        if not isinstance(desc, dict):
            continue
        found_codec = False
        for rank, keys in ((0, ("h264", "avc")), (1, ("hevc", "h265"))):
            for key in keys:
                cand = desc.get(key)
                if cand is None:
                    continue
                items = cand if isinstance(cand, list) else [cand]
                reps = [rep for item in items for rep in _ks_reps(item)]
                if reps:
                    found_codec = True
                    tracks.extend((rank, rep) for rep in reps)
                    break
        if not found_codec:
            tracks.extend((0, rep) for rep in _ks_reps(desc))
    return [
        (rank, track)
        for rank, track in tracks
        if isinstance(track, dict)
        and not track.get("hidden")
        and ks_is_media_url(track.get("url"))
    ]


def ks_groups(session, rid, info, listing=None, *, attempt=None):
    if listing and str(listing["author"]["id"]) == rid:
        stream, author = listing, listing["author"]
    else:
        status, stream, author = ks_room(session, rid)
        if status == "offline":
            info.offline = True
            info.author = author.get("name", "")
            return {}
    info.stream_id = str(stream.get("id") or "")
    info.author = author.get("name", "")
    title = stream.get("caption") or author.get("description") or ""
    info.title = " ".join(str(title).split())
    by_key = {}
    seen = set()
    for rank, track in ks_tracks(stream.get("playUrls")):
        url = str(track["url"]).strip()
        if url in seen:
            continue
        seen.add(url)
        key = str(track.get("qualityType") or track.get("id") or track.get("level") or "source")
        score = (int(track.get("level") or 0), int(track.get("bitrate") or 0))
        info.names.setdefault(key, str(track.get("name") or track.get("shortName") or "默认"))
        with suppress(Exception):
            source = media(session, url, KS_HEADERS)
            if attempt:
                attempt.details[source] = dict(track, vcodec="hevc" if rank else track.get("codec"))
            entry = by_key.setdefault(key, [score, []])
            if score > entry[0]:
                entry[0] = score
            entry[1].append((rank, source))
    groups = {
        key: [src for _, src in sorted(streams, key=lambda pair: pair[0])]
        for key, (_, streams) in sorted(by_key.items(), key=lambda item: item[1][0], reverse=True)
    }
    if not groups and ks_is_media_url(stream.get("url")):
        groups["default"] = [media(session, stream["url"], KS_HEADERS)]
        info.names["default"] = "默认"
    return groups


def douyu_groups(session, rid, info, wanted, auth=None, on_auth=None, *, attempt=None):
    """Request Douyu H5 play URLs using guest or logged-in session DID, grouped by acknowledged rate."""
    from auth_live import (
        douyu_cookie_header,
        douyu_needs_refresh,
        douyu_refresh_session,
        douyu_session_token,
    )

    with suppress(ImportError):
        from streamlink.plugins.douyu import TLSPartialVerifyAdapter

        session.http.mount("https://", TLSPartialVerifyAdapter())

    active_auth = dict(auth) if isinstance(auth, dict) else {}
    if active_auth and douyu_needs_refresh(active_auth):
        renewed = douyu_refresh_session(session.http, active_auth)
        if renewed:
            active_auth = renewed
            if on_auth:
                on_auth(renewed)

    def make_headers(use_auth):
        fallback_did = os.urandom(16).hex()
        if use_auth:
            did_val, cookie_val = douyu_cookie_header(use_auth, fallback_did)
        else:
            did_val, cookie_val = fallback_did, f"dy_did={fallback_did}; acf_did={fallback_did}"
        play_hdrs = {
            "Origin": "https://www.douyu.com",
            "Referer": BASE["douyu"] + rid,
            "User-Agent": BROWSER_UA,
            "Cookie": cookie_val,
        }
        api_hdrs = {
            **play_hdrs,
            "Accept": "application/json, text/plain, */*",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.7",
        }
        return did_val, api_hdrs, play_hdrs, bool(use_auth and douyu_session_token(cookie_val))

    did, headers, stream_headers, has_login = make_headers(active_auth)
    enc_state = [None, 0]

    def reset_headers(use_auth):
        nonlocal did, headers, stream_headers, has_login
        did, headers, stream_headers, has_login = make_headers(use_auth)
        enc_state[0] = None

    def try_renew():
        nonlocal active_auth
        if not active_auth.get("ltp0"):
            return False
        renewed = douyu_refresh_session(session.http, active_auth)
        if not renewed:
            return False
        active_auth = renewed
        reset_headers(active_auth)
        if on_auth:
            on_auth(renewed)
        return True

    def drop_auth(reset=False):
        nonlocal active_auth, has_login
        active_auth = {}
        has_login = False
        if reset:
            reset_headers({})
        if on_auth:
            on_auth({})

    def get_enc(force=False):
        if not force and enc_state[0] is not None:
            return enc_state[0], int(time.time()) + enc_state[1]
        resp = session.http.get(DOUYU_ENC, params={"did": did}, headers=headers, timeout=7)
        try:
            server_ts = int(parsedate_to_datetime(resp.headers.get("date", "")).timestamp())
        except (TypeError, ValueError, OverflowError):
            server_ts = int(time.time())
        payload = resp.json()
        data = payload.get("data")
        if payload.get("error") != 0 or not isinstance(data, dict) or not data.get("enc_data"):
            raise ValueError
        enc_state[0] = data
        enc_state[1] = server_ts - int(time.time())
        return data, server_ts

    def fetch(rate, cdn=""):
        for attempt in range(2):
            try:
                enc, ts = get_enc(force=attempt > 0)
                auth_sig = douyu_auth(rid, ts, enc)
                resp = session.http.post(
                    DOUYU_PLAY + rid,
                    data={
                        "enc_data": enc["enc_data"],
                        "tt": str(ts),
                        "did": did,
                        "auth": auth_sig,
                        "cdn": cdn,
                        "rate": str(rate),
                        "hevc": "0",
                        "fa": "0",
                        "ive": "0",
                        "ver": "Douyu_new",
                        "iar": "0",
                    },
                    headers={**headers, "Content-Type": "application/x-www-form-urlencoded"},
                    timeout=7,
                ).json()
                data = resp.get("data")
                if resp.get("error") == 0 and isinstance(data, dict):
                    return data
            except Exception:
                if attempt == 0 and has_login:
                    try_renew()
                elif attempt == 1:
                    raise
        raise ValueError

    groups = {}
    seen = set()
    order = []
    diamond_rates = set()

    def record(data):
        for item in data.get("multirates") or []:
            if not isinstance(item, dict) or item.get("rate") is None:
                continue
            key = str(item["rate"])
            if key not in order:
                order.append(key)
            if item.get("name"):
                info.names[key] = str(item["name"])
            if item.get("diamondFan") in (1, "1", True):
                diamond_rates.add(key)
        ack = data.get("rate")
        if isinstance(ack, bool):
            ack = None
        elif isinstance(ack, str) and ack.strip().isdigit():
            ack = int(ack.strip())
        key = str(ack) if isinstance(ack, int) and ack >= 0 else "0"
        if key not in order:
            order.append(key)
        url = douyu_play_url(data)
        if url in seen:
            return key
        seen.add(url)
        groups.setdefault(key, []).append(media(session, url, stream_headers))
        return key

    first_rate = int(wanted) if wanted and wanted.isdigit() else 0
    try:
        first_data = fetch(first_rate)
    except Exception:
        if not has_login:
            raise
        # A stale or rejected login cookie must not prevent guest playback.
        drop_auth(reset=True)
        first_data = fetch(first_rate)
    primary_key = record(first_data)

    # If logged in and rate=0 (non-diamondFan) was still downgraded, attempt one forced renewal.
    if (
        has_login
        and first_rate == 0
        and "0" in order
        and "0" not in diamond_rates
        and primary_key != "0"
    ):
        if try_renew():
            with suppress(Exception):
                retry_data = fetch(0)
                retry_key = record(retry_data)
                if retry_key == "0":
                    first_data = retry_data
                    primary_key = retry_key
        if primary_key != "0":
            drop_auth()

    def finish():
        cdns = []
        for item in first_data.get("cdnsWithName") or []:
            code = str(item.get("cdn") or "").strip() if isinstance(item, dict) else ""
            if code and code not in cdns:
                cdns.append(code)
        cdns.sort(key=lambda code: code.startswith("scdn"))
        current_cdn = str(first_data.get("rtmp_cdn") or "").strip()
        for cdn in [code for code in cdns if code != current_cdn][:1]:
            with suppress(Exception):
                record(fetch(int(primary_key), cdn))

        queried = {str(first_rate), primary_key}
        for key in list(order):
            if attempt and not attempt.current():
                break
            if key in queried or not key.isdigit():
                continue
            queried.add(key)
            if len(queried) > 6:
                break
            with suppress(Exception):
                queried.add(record(fetch(int(key))))

        for code, desc in DOUYU_DEFAULT_NAMES:
            info.names.setdefault(code, desc)

        locked = [
            key for key in order if key not in groups and key not in diamond_rates and not has_login
        ]
        info.locked = locked
        info.menu_keys = [key for key in order if key in groups or key in locked]
        return {key: groups[key] for key in order if key in groups}

    if attempt and (primary_key == wanted or (not wanted and (not has_login or order[0] == primary_key))):
        if attempt.preview(primary_key, groups[primary_key], finish):
            return {primary_key: groups[primary_key]}
    return finish()


def bili_groups(session, rid, info, wanted, auth=None, on_auth=None, *, attempt=None):
    """Advertised quality tiers can differ from those delivered to the guest."""
    from auth_live import bili_cookie_header, bili_verify_session

    bili_cookie = bili_cookie_header(auth)
    has_login = bool(bili_cookie)
    req_headers = {**BILI_HEADERS, "Cookie": bili_cookie} if has_login else BILI_HEADERS

    def fetch(qn):
        params = {
            "room_id": rid,
            "protocol": "0,1",
            "format": "0,1,2",
            "codec": "0,1",
            "qn": qn,
            "platform": "web",
            "ptype": "8",
            "dolby": "5",
            "panorama": "1",
            "mask": "0",
            "no_playurl": "0",
        }
        obj = session.http.get(
            BILI_API + "xlive/web-room/v2/index/getRoomPlayInfo", params=params, headers=req_headers
        ).json()
        return obj["data"]["playurl_info"]["playurl"]

    groups = {}
    seen = set()

    def add(key, url, fmt, codec):
        # Different signed links and CDNs for one tier are alternatives, not new tiers.
        if not key.isdigit() or int(key) <= 0 or url in seen:
            return
        seen.add(url)
        with suppress(Exception):
            source = media(session, url, BILI_HEADERS, fmt != "flv")
            rank = {"flv": 0, "ts": 2, "fmp4": 4}[fmt] + int(codec == "hevc")
            groups.setdefault(key, []).append((rank, source))

    def collect(pl):
        for desc in pl.get("g_qn_desc", []):
            info.names[str(desc["qn"])] = desc["desc"]
        rates = set()
        for stream in pl.get("stream", []):
            for fmt in stream.get("format", []):
                kind = fmt.get("format_name")
                if kind not in ("flv", "ts", "fmp4"):
                    continue
                for codec in fmt.get("codec", []):
                    enc = codec.get("codec_name")
                    if enc not in ("avc", "hevc"):
                        continue
                    key = str(codec.get("current_qn", ""))
                    rates.update(int(q) for q in codec.get("accept_qn", []) if str(q).isdigit())
                    for cdn in codec.get("url_info", [])[:2]:
                        add(key, cdn["host"] + codec["base_url"] + cdn["extra"], kind, enc)
        return rates

    def legacy(q):
        r = session.http.get(
            BILI_API + "room/v1/Room/playUrl",
            params={"cid": rid, "quality": q, "platform": "web"},
            headers=req_headers,
            timeout=5,
        ).json()["data"]
        key = str(r.get("current_qn", ""))
        for d in r.get("quality_description") or []:
            if d.get("qn") and d.get("desc"):
                info.names.setdefault(str(d["qn"]), d["desc"])
        for d in r.get("durl", [])[:2]:
            add(key, d["url"], "flv", "avc")
        return r

    first = int(wanted) if wanted and wanted.isdigit() else 10000
    rates = set()
    with suppress(Exception):
        rates = collect(fetch(first))
    def ordered(key):
        return [stream for _, stream in sorted(groups[key], key=lambda pair: pair[0])]

    def finish():
        nonlocal has_login
        for qn in sorted(rates - {first}, reverse=True)[:6]:
            if attempt and not attempt.current():
                return {}
            if str(qn) not in groups:
                with suppress(Exception):
                    rates.update(collect(fetch(qn)))
        if len(groups) < 2:
            # Check the public playback endpoint too. Only use an explicitly reported quality.
            with suppress(Exception):
                r = legacy(4)
                for q in list(r.get("accept_quality") or [])[:4]:
                    if attempt and not attempt.current():
                        return {}
                    if str(q) not in ("4", str(r.get("current_quality"))):
                        with suppress(Exception):
                            legacy(q)
        with suppress(Exception):
            room = _bili_room_metadata(session, rid)
            info.author = room.get("uname") or ""
            info.title = room.get("title", "")
            if room.get("room_id"):
                info.room_id = str(room["room_id"])
            if room.get("live_status") == 0:
                info.offline = True
            elif room.get("live_status") == 2:
                info.replay = True
        for code, desc in BILI_DEFAULT_NAMES:
            info.names.setdefault(code, desc)

        max_delivered = max((int(k) for k in groups if k.isdigit()), default=0)
        missing_high = [
            str(q) for q in sorted(rates, reverse=True) if str(q) not in groups and q > max_delivered
        ]
        if has_login and missing_high:
            # Verify whether the stored Bilibili session expired when high tiers were still withheld.
            if bili_verify_session(session.http, auth) is False:
                has_login = False
                if on_auth:
                    on_auth({})
        locked = missing_high if not has_login else []
        info.locked = locked
        all_qns = sorted({int(k) for k in groups if k.isdigit()} | {int(k) for k in locked}, reverse=True)
        info.menu_keys = [str(q) for q in all_qns]
        return {
            k: ordered(k)
            for k in sorted(groups, key=int, reverse=True)
        }

    if attempt and groups:
        key = str(first) if wanted else max(groups, key=int)
        if (not wanted or key == wanted) and key in groups and attempt.preview(key, ordered(key), finish):
            return {key: ordered(key)}
    return finish()


def extra_menu(site, rid, session, info, wanted, listing=None, auth=None, on_auth=None, *, attempt=None):
    if site == "bili":
        groups = {}
        with suppress(Exception):
            groups = bili_groups(
                session, rid, info, wanted, auth=auth, on_auth=on_auth, attempt=attempt
            )
        if not groups:
            from streamlink.plugins.bilibili import Bilibili

            plugin = Bilibili(session, BASE["bili"] + rid)
            streams = plugin.streams()
            if "best" in streams:
                groups["default"] = [streams["best"]]
                info.names["default"] = "默认"
                info.title = plugin.title or info.title
                info.author = plugin.author or info.author
    elif site == "ks":
        groups = ks_groups(session, rid, info, listing, attempt=attempt)
    else:
        real_rid, room = rid, {}
        try:
            real_rid, room = douyu_room(session, rid)
        except Exception:
            if not rid.isdigit():
                raise
        info.room_id = real_rid
        if room:
            info.title = room.get("room_name") or ""
            info.author = room.get("nickname") or room.get("owner_name") or ""
            if str(room.get("show_status")) in ("0", "2"):
                info.offline = True
                return info, {}, {}
            if str(room.get("videoLoop")) == "1":
                info.replay = True
        groups = {}
        with suppress(Exception):
            groups = douyu_groups(
                session, real_rid, info, wanted, auth=auth, on_auth=on_auth, attempt=attempt
            )
        if not groups:
            from streamlink.plugins.douyu import Douyu

            from selectors_live import choices

            def names(response, *args, **kwargs):
                if "/getH5Play" in response.url:
                    with suppress(ValueError, KeyError, TypeError):
                        for rate in response.json()["data"]["multirates"]:
                            key = str(rate["bit"]) + "k" if rate["bit"] else "source"
                            info.names[key] = rate["name"]

            resolver = Douyu(session, BASE["douyu"] + real_rid)
            session.http.hooks["response"].append(names)
            try:
                streams = resolver.streams()
            finally:
                session.http.hooks["response"].remove(names)
            groups = choices(site, streams)
            if not info.title:
                info.title = resolver.title or ""
            if not info.author:
                info.author = resolver.author or ""
    return info, groups, {}
