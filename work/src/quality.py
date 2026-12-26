"""Room-specific quality information published by the live players."""

import base64
import json
import re
from contextlib import suppress
from urllib.parse import parse_qsl, urlsplit

from selectors_live import choices, label

DOUYIN_RANK = {
    "origin": 6,
    "uhd": 5,
    "full_hd1": 5,
    "hd": 4,
    "hd1": 4,
    "sd": 3,
    "sd2": 3,
    "ld": 2,
    "sd1": 2,
    "md": 1,
    "ld1": 1,
}


def page_values(text):
    for match in re.finditer(r'self\.__pace_f\.push\(\[\d+,("(?:[^"\\]|\\.)*")]\)', text):
        with suppress(ValueError):
            yield json.loads(match[1])


def room_infos(value):
    if "roomStore" not in value or "streamStore" not in value:
        return
    try:
        cells = json.loads(value.split(":", 1)[1])
        for cell in cells:
            if isinstance(cell, dict):
                info = cell.get("state", {}).get("roomStore", {}).get("roomInfo")
                if isinstance(info, dict):
                    yield info
    except (ValueError, TypeError, AttributeError, IndexError):
        return


def _douyin_info_status(info):
    room = info.get("room") or {}
    if not isinstance(room, dict):
        return "unknown"
    if room.get("status") in (2, "2"):
        return "live"
    if room.get("status") in (4, "4") or (info.get("anchor") and "room" in info and not room):
        return "offline"
    return "unknown"


def douyin_status(text):
    # Match frames(): a live room takes precedence over an offline placeholder.
    result = "unknown"
    for value in page_values(text):
        for info in room_infos(value):
            state = _douyin_info_status(info)
            if state == "live":
                return state
            if state == "offline":
                result = state
    return result


def huya_status(text):
    match = re.search(r"\bTT_ROOM_DATA\s*=\s*", text)
    if not match:
        return "unknown"
    with suppress(ValueError, TypeError):
        room, _ = json.JSONDecoder().raw_decode(text, match.end())
        if not isinstance(room, dict):
            return "unknown"
        if room.get("isReplay") in (True, "true", "1"):
            return "replay"
        if room.get("isOn") in (True, "true", "1") or room.get("state") == "ON":
            return "live"
        if room.get("isOn") in (False, "false", "0") or room.get("state") == "OFF":
            return "offline"
    return "unknown"


def frames(text):
    refs = {}
    pending = ""
    for value in page_values(text):
        if pending:
            refs[pending] = value
            pending = ""
        if item := re.search(r"(?:^|\n)([0-9a-fA-F]+):T[0-9a-fA-F]+,(.*)$", value, re.S):
            name, content = item.groups()
            if content:
                refs[name] = content
            else:
                pending = name
        if value.startswith("{") and "sdk_params" in value:
            with suppress(ValueError):
                candidate = json.loads(value)
                if "data" in candidate and isinstance(candidate["data"], dict):
                    refs.setdefault("media", []).append(candidate)
        for info in room_infos(value):
            state = _douyin_info_status(info)
            if state == "live":
                refs["room"] = info.get("room")
            elif state == "offline":
                refs["offline"] = True
    return refs


def describe(q, fallback=""):
    name = str(q.get("name", "")).strip()[:20]
    if name:
        return name
    if fallback:
        return str(fallback).strip()[:20]
    key = str(q.get("sdk_key") or "").strip()
    return label(key.lower()) if key else "默认"


def short_name(value):
    name = re.sub(
        r"(?i)\s*\d{3,4}\s*[x×]\s*\d{3,4}|\s*\d{3,4}p(?:\d{2,3})?|\s*\d{2,3}\s*(?:fps|帧(?:/秒)?)",
        "",
        value,
    )
    name = re.sub(r"(?i)\s*[（(]?[24]k[）)]?", "", name).strip(" ·-_（）()")
    name = re.sub(r"(?<=[画清光质])\s*(?:24|25|30|50|60|90|120)$", "", name)
    return name or "原画"


def _safe_int(value):
    try:
        return int(value)
    except (ValueError, TypeError):
        return 0


def _normalize_url(raw_link):
    if not raw_link or not isinstance(raw_link, str):
        return ""
    endpoint = urlsplit(raw_link.strip())
    if endpoint.scheme not in ("http", "https") or not endpoint.hostname:
        return ""
    return endpoint._replace(scheme="https").geturl()


def _is_douyin_audio_only(key, sdk_params=None, url=""):
    if str(key or "").strip().lower() == "ao":
        return True
    if isinstance(sdk_params, dict):
        flag = sdk_params.get("only_audio")
        if flag in (1, True) or str(flag or "").strip().lower() in ("1", "true"):
            return True
    if url:
        for param, value in parse_qsl(urlsplit(url).query, keep_blank_values=True):
            if param.lower() == "only_audio" and value.strip().lower() in ("1", "true"):
                return True
    return False


def _case_lookup(mapping, key):
    if not isinstance(mapping, dict):
        return None
    if key in mapping:
        return mapping[key]
    low = key.lower()
    for name, value in mapping.items():
        if str(name).lower() == low:
            return value
    return None


def _huya_multi_stream_info(text):
    """Extract Huya vMultiStreamInfo from JSON or Base64 hyPlayerConfig.stream."""
    match = re.search(
        r'var\s+hyPlayerConfig\s*=\s*\{(?:(?!</script>).)*?(["\']?)stream\1\s*:\s*',
        text,
        re.S | re.I,
    )
    if match:
        pos = match.end()
        payload = None
        if pos < len(text) and text[pos] in ('"', "'"):
            end = text.find(text[pos], pos + 1)
            if end > pos + 1:
                with suppress(ValueError, TypeError):
                    decoded = base64.b64decode(text[pos + 1 : end]).decode("utf-8", errors="strict")
                    payload = json.loads(decoded)
        elif pos < len(text) and text[pos] == "{":
            with suppress(ValueError):
                payload, _ = json.JSONDecoder().raw_decode(text, pos)
        items = payload.get("vMultiStreamInfo") if isinstance(payload, dict) else None
        if isinstance(items, list):
            return [item for item in items if isinstance(item, dict)]

    # Fallback for partial HTML fragments without the full hyPlayerConfig wrapper.
    items = []
    for rec in re.findall(r'\{[^{}]*?"iBitRate"[^{}]*?\}', text):
        with suppress(ValueError):
            item = json.loads(rec)
            if isinstance(item, dict):
                items.append(item)
    return items


def _is_huya_abnormal(display_name):
    text = display_name.strip().upper()
    return "HDR" in text or text == "4K"


def _detail_tag(detail):
    if not isinstance(detail, dict):
        return ""
    res = str(detail.get("resolution") or "").strip()
    if match := re.search(r"(\d{3,4})\s*[x×]\s*(\d{3,4})", res, re.I):
        h = min(int(match[1]), int(match[2]))
        if h >= 360:
            return f"{h}P"
    for field in ("vbitrate", "bitrate", "v_bit_rate", "vbitrate_kbps"):
        val = _safe_int(detail.get(field))
        if val > 0:
            kbps = val // 1000 if val > 100000 else val
            if kbps >= 1000:
                return f"{kbps / 1000:.1f}".rstrip("0").rstrip(".") + "M"
            return f"{kbps}K"
    return ""


class RoomInfo:
    def __init__(self, site):
        self.site = site
        self.names = {}
        self.extra = {}
        self.variants = {}
        self.detail = {}
        self.skip_keys = set()
        self.locked = []
        self.menu_keys = []
        self.offline = False
        self.replay = False
        self.title = ""
        self.author = ""
        self.room_id = ""
        self.stream_id = ""
        self.ttwid = ""

    def read(self, response, *args, **kwargs):
        # Leave stream bodies untouched, including when this hook is reused by HTTPStream.
        if kwargs.get("stream") or response.status_code != 200:
            return
        with suppress(AttributeError):
            ttwid = response.cookies.get("ttwid")
            if ttwid and not self.ttwid:
                self.ttwid = str(ttwid)
        with suppress(ValueError, KeyError, TypeError, AttributeError, StopIteration):
            if self.site == "hy":
                self.huya(response.text)
            else:
                self.douyin(response.text)

    def huya(self, text):
        state = huya_status(text)
        if state == "replay":
            self.replay = True
        elif state == "offline":
            self.offline = True
        normal_keys = set()
        abnormal_keys = set()
        fallback_names = {}
        for info in _huya_multi_stream_info(text):
            if "iBitRate" not in info:
                continue
            rate = _safe_int(info["iBitRate"])
            if rate < 0:
                continue
            disp = str(info.get("sDisplayName") or "").strip()[:28]
            if not disp:
                continue
            key = "source" if rate == 0 else f"{rate}k"
            if _is_huya_abnormal(disp):
                abnormal_keys.add(key)
                fallback_names.setdefault(key, disp)
            else:
                normal_keys.add(key)
                self.names.setdefault(key, disp)
        for key, disp in fallback_names.items():
            self.names.setdefault(key, disp)
        self.skip_keys = abnormal_keys - normal_keys

    def douyin(self, text):
        refs = frames(text)
        if "room" not in refs:
            if refs.get("offline"):
                self.offline = True
            return
        self.douyin_room_data(refs["room"], refs)

    def douyin_room_data(self, room, refs=None):
        refs = refs or {}
        status = room.get("status")
        if status is not None and str(status) != "2":
            if str(status) == "4":
                self.offline = True
            return
        self.room_id = str(room.get("id_str") or room.get("id") or "")
        self.title = room.get("title", "") or ""
        self.author = (room.get("owner") or {}).get("nickname", "") or ""
        stream = room.get("stream_url") or {}
        res_names = stream.get("resolution_name") if isinstance(stream.get("resolution_name"), dict) else {}
        seen_paths = set()
        self._parse_douyin_sdk_data(stream, refs, res_names, seen_paths)
        if not self.extra:
            self._parse_douyin_pull_maps(stream, res_names, seen_paths)

    def _parse_douyin_sdk_data(self, stream, refs, res_names, seen_paths):
        live_core = stream.get("live_core_sdk_data")
        pd = live_core.get("pull_data") if isinstance(live_core, dict) else None
        if not isinstance(pd, dict) or pd.get("stream_data") is None:
            return
        raw = pd["stream_data"]
        if isinstance(raw, str) and raw.startswith("$"):
            raw = refs.get(raw[1:])
            if not raw:
                # Only use media data linked to this room by an identical published video path.
                urls = {urlsplit(s).path for s in (stream.get("flv_pull_url") or {}).values() if s}
                raw = next(
                    (
                        v
                        for v in refs.get("media", [])
                        if any(
                            urlsplit(item.get("main", {}).get("flv", "")).path in urls
                            for item in v["data"].values()
                            if isinstance(item, dict)
                        )
                    ),
                    None,
                )
        source = None
        if isinstance(raw, str) and raw.strip():
            with suppress(ValueError):
                source = json.loads(raw)
        elif isinstance(raw, dict):
            source = raw
        data_map = source.get("data") if isinstance(source, dict) else None
        if not isinstance(data_map, dict):
            return
        options = pd.get("options") if isinstance(pd.get("options"), dict) else {}
        qualities = options.get("qualities") if isinstance(options.get("qualities"), list) else []
        if not qualities:
            qualities = [{"sdk_key": k} for k in data_map if isinstance(k, str)]
        ordered = sorted(
            (q for q in qualities if isinstance(q, dict)),
            key=lambda q: (
                _safe_int(q.get("level")),
                DOUYIN_RANK.get(str(q.get("sdk_key") or "").lower(), 0),
                _safe_int(q.get("v_bit_rate")),
            ),
            reverse=True,
        )
        detail_keys = (
            "resolution",
            "vbitrate",
            "bitrate",
            "vcodec",
            "fps",
            "v_bit_rate",
            "width",
            "height",
            "vbitrate_kbps",
        )
        for info in ordered:
            key = str(info.get("sdk_key") or "").strip()
            if info.get("disable") not in (None, False, 0, "0") or not key or _is_douyin_audio_only(key):
                continue
            entry = _case_lookup(data_map, key)
            if not isinstance(entry, dict):
                continue
            flv_links = []
            hls_links = []
            for spec in ("main", "backup"):
                item = entry.get(spec) or {}
                if not isinstance(item, dict):
                    continue
                sdk = {}
                with suppress(ValueError, KeyError, TypeError, AttributeError):
                    parsed_sdk = json.loads(item["sdk_params"])
                    if isinstance(parsed_sdk, dict):
                        sdk = parsed_sdk
                if _is_douyin_audio_only(key, sdk):
                    continue
                for field, bucket in (("flv", flv_links), ("hls", hls_links)):
                    link = _normalize_url(item.get(field))
                    if link and not _is_douyin_audio_only(key, sdk, link) and link not in bucket:
                        bucket.append(link)
                        if sdk:
                            self.variants[link] = {
                                k.lower(): v for k, v in sdk.items() if k.lower() in detail_keys
                            }
                if sdk and key not in self.detail:
                    self.detail[key] = {k: v for k, v in sdk.items() if k.lower() in detail_keys}
            links = flv_links or hls_links
            if not links:
                continue
            paths = {urlsplit(link).path for link in links if urlsplit(link).path}
            if paths and paths.issubset(seen_paths):
                continue
            seen_paths.update(paths)
            self.extra[key] = links
            self.names[key] = describe(info, _case_lookup(res_names, key) or "")

    def _parse_douyin_pull_maps(self, stream, res_names, seen_paths):
        flv_map = stream.get("flv_pull_url") if isinstance(stream.get("flv_pull_url"), dict) else {}
        hls_map = (
            stream.get("hls_pull_url_map") if isinstance(stream.get("hls_pull_url_map"), dict) else {}
        )
        keys = sorted(
            {str(k).strip() for k in (*flv_map, *hls_map) if str(k).strip()},
            key=lambda k: DOUYIN_RANK.get(k.lower(), 0),
            reverse=True,
        )
        for key in keys:
            if _is_douyin_audio_only(key):
                continue
            link = _normalize_url(_case_lookup(flv_map, key)) or _normalize_url(
                _case_lookup(hls_map, key)
            )
            if not link or _is_douyin_audio_only(key, url=link):
                continue
            path = urlsplit(link).path
            if path and path in seen_paths:
                continue
            if path:
                seen_paths.add(path)
            norm_key = key.lower()
            self.extra[norm_key] = [link]
            self.names[norm_key] = describe({"sdk_key": norm_key}, _case_lookup(res_names, key) or "")

    def streams(self, session, legacy):
        if not self.extra:
            groups = choices(self.site, legacy)
            if self.skip_keys:
                filtered = {k: v for k, v in groups.items() if k not in self.skip_keys}
                if filtered:
                    return filtered
            return groups
        from streamlink.stream.hls import HLSStream
        from streamlink.stream.http import HTTPStream

        return {
            name: [
                HLSStream(session, url) if ".m3u8" in urlsplit(url).path.lower() else HTTPStream(session, url)
                for url in urls
            ]
            for name, urls in self.extra.items()
        }

    def options(self, keys):
        key_list = list(keys)
        raws = [self.names.get(k, label(k)).strip() for k in key_list]
        shorts = [short_name(n) for n in raws]
        peers_by_short = {}
        for idx, short in enumerate(shorts):
            peers_by_short.setdefault(short, []).append(idx)
        resolved = list(shorts)
        for short, peers in peers_by_short.items():
            if len(peers) == 1:
                continue
            cleaned = [" ".join(raws[j].replace(" · ", " ").split()) for j in peers]
            if len(set(cleaned)) > 1:
                for pos, j in enumerate(peers):
                    resolved[j] = cleaned[pos]
                continue
            tagged = [
                f"{short} {tag}".strip() if (tag := _detail_tag(self.detail.get(key_list[j]))) else short
                for j in peers
            ]
            if len(set(tagged)) > 1:
                for pos, j in enumerate(peers):
                    resolved[j] = tagged[pos]
        return [[key, resolved[idx]] for idx, key in enumerate(key_list)]


def menu(site, url, session):
    info = RoomInfo(site)
    if site == "hy":
        from streamlink.plugins.huya import Huya as Resolver
    else:
        from streamlink.plugins.douyin import Douyin as Resolver
    resolver = Resolver(session, url)
    session.http.hooks["response"].append(info.read)
    streams = {}
    try:
        streams = resolver.streams()
    except Exception:
        if not info.extra:
            raise
    finally:
        session.http.hooks["response"].remove(info.read)
    if not info.title:
        info.title = getattr(resolver, "title", "") or ""
    if not info.author:
        info.author = getattr(resolver, "author", "") or ""
    if not info.ttwid:
        with suppress(AttributeError):
            info.ttwid = str(session.http.cookies.get("ttwid") or "")
    return info, info.streams(session, streams), streams
