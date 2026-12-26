"""Room addresses and public share links shared by playback and status queries."""

import re
from urllib.parse import parse_qs, urljoin, urlsplit

BASE = {
    "dy": "https://live.douyin.com/",
    "hy": "https://www.huya.com/",
    "douyu": "https://www.douyu.com/",
    "bili": "https://live.bilibili.com/",
    "ks": "https://live.kuaishou.com/u/",
}
KS_ROOT = "https://live.kuaishou.com/"
DOUYU_HOSTS = {"douyu.com", "www.douyu.com", "m.douyu.com"}
KS_HOSTS = {
    "live.kuaishou.com",
    "www.kuaishou.com",
    "live.kuaishou.cn",
    "c.kuaishou.com",
    "m.gifshow.com",
    "livev.m.chenzhongtech.com",
    "v.m.chenzhongtech.com",
}
_ID_PATTERN = r"[A-Za-z0-9_-]{1,64}"
_ID_RE = re.compile(_ID_PATTERN)
_DOUYU_TOPIC_RE = re.compile(rf"/topic/{_ID_PATTERN}/?", re.IGNORECASE)
_DOUYU_PATH_RE = re.compile(rf"/(?:(?:topic|room|room/share|beta)/)?({_ID_PATTERN})/?", re.IGNORECASE)
_BILI_PATH_RE = re.compile(r"/(?:(?:blanc|h5)/)?([0-9]{1,19})/?", re.IGNORECASE)
_KS_PATH_RE = re.compile(rf"/(?:u|fw/live|live|profile)/({_ID_PATTERN})/?", re.IGNORECASE)


def _direct_extra(parts):
    host = (parts.hostname or "").lower()
    if host not in DOUYU_HOSTS and host != "live.bilibili.com" and host not in KS_HOSTS:
        return None
    if parts.scheme not in ("http", "https") or parts.username or parts.port not in (None, 80, 443):
        raise ValueError
    if host in DOUYU_HOSTS:
        if _DOUYU_TOPIC_RE.fullmatch(parts.path):
            for key, values in parse_qs(parts.query).items():
                if key.lower() == "rid" and values:
                    rid = values[0]
                    if _ID_RE.fullmatch(rid):
                        return "douyu", rid
                    raise ValueError
        match = _DOUYU_PATH_RE.fullmatch(parts.path)
        if not match:
            raise ValueError
        return "douyu", match[1]
    if host == "live.bilibili.com":
        match = _BILI_PATH_RE.fullmatch(parts.path)
        if not match:
            raise ValueError
        return "bili", match[1]
    match = _KS_PATH_RE.fullmatch(parts.path)
    if not match:
        raise ValueError
    return "ks", match[1]


def parse_extra(raw):
    """Only receive canonical room addresses and public share links from AppKit."""
    parts = urlsplit(raw if "://" in raw else "https://" + raw)
    host = (parts.hostname or "").lower()
    site = {"b23.tv": "bili", "v.kuaishou.com": "ks"}.get(host)
    if site:
        import requests

        parts = urlsplit(raw)
        allowed = {
            "bili": {"b23.tv", "live.bilibili.com"},
            "ks": {"v.kuaishou.com"} | KS_HOSTS,
        }[site]
        path_re = _BILI_PATH_RE if site == "bili" else _KS_PATH_RE
        for _ in range(4):
            host = (parts.hostname or "").lower()
            if (
                parts.scheme != "https"
                or host not in allowed
                or parts.username
                or parts.port not in (None, 443)
            ):
                raise ValueError
            match = path_re.fullmatch(parts.path)
            if match and host not in ("b23.tv", "v.kuaishou.com"):
                return site, match[1]
            with requests.get(parts.geturl(), stream=True, allow_redirects=False, timeout=6) as response:
                if not response.is_redirect:
                    raise ValueError
                parts = urlsplit(urljoin(parts.geturl(), response.headers["Location"]))
        raise ValueError
    return _direct_extra(parts)


def normalize(raw, platform, notify=None):
    # Strip tracking parameters and extra text in a copied share message.
    raw = raw.strip()
    extra = parse_extra(raw)
    if extra:
        return extra
    pattern = r"(?i)(?:https?://)?(?:(?:v|live|www)\.douyin\.com|(?:www\.|m\.)?huya\.com)/[A-Za-z0-9_-]+/?"
    link = re.search(pattern, raw)
    if not link:
        if _ID_RE.fullmatch(raw):
            return platform, raw
        raise ValueError
    value = link[0].split("://")[-1]
    uri = urlsplit("https://" + value)
    if uri.hostname == "v.douyin.com":
        import requests

        if notify:
            notify("正在展开抖音分享链接…")
        for _ in range(4):
            if uri.hostname not in (
                "v.douyin.com",
                "www.douyin.com",
                "webcast.amemv.com",
                "live.douyin.com",
            ):
                raise ValueError
            if uri.hostname == "live.douyin.com":
                break
            if match := re.search(r"/reflow/(\d{19})(?:/|$)", uri.path):
                return "dy", match[1]
            with requests.get(uri.geturl(), allow_redirects=False, stream=True, timeout=7) as response:
                target = urlsplit(urljoin(uri.geturl(), response.headers.get("Location", "")))
                if (
                    target.scheme != "https"
                    or target.username
                    or target.port not in (None, 443)
                    or target == uri
                ):
                    raise ValueError
                uri = target
    if uri.hostname in ("huya.com", "www.huya.com", "m.huya.com"):
        platform = "hy"
    elif uri.hostname == "live.douyin.com":
        platform = "dy"
    else:
        raise ValueError
    rid = uri.path.strip("/")
    if not _ID_RE.fullmatch(rid):
        raise ValueError
    return platform, rid


def douyin_room(rid):
    # Adapted from wbt5/real-url douyin.py, for a 19-digit internal room id.
    import requests

    resp = requests.get(
        "https://webcast.amemv.com/webcast/room/reflow/info/",
        params={"type_id": "0", "live_id": "1", "room_id": rid, "app_id": "1128"},
        timeout=7,
    )
    resp.raise_for_status()
    return resp.json()["data"]["room"]
