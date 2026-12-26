"""Turn Streamlink's aliases and CDN variants into distinct resolutions or bitrates."""

import re

LABELS = {
    "source": "原画",
    "origin": "原画",
    "full_hd1": "全高清",
    "hd1": "高清",
    "sd2": "标清（高）",
    "sd1": "标清",
    "ld1": "流畅",
    "uhd": "超高清",
    "legacy": "默认画质",
}


def choices(site, streams):
    groups = {}
    for name, stream in reversed(list(streams.items())):
        if name in {"best", "worst", "best-unfiltered", "worst-unfiltered"}:
            continue
        key = re.sub(r"_alt\d*$", "", name)
        if site == "hy":
            key = key.rpartition("_")[-1] or key
        if re.fullmatch(r"[a-zA-Z0-9_+.\-]{1,64}", key):
            groups.setdefault(key, []).append(stream)
    if not groups and "best" in streams:
        groups["legacy"] = [streams["best"]]
    return groups


def label(key):
    if key in LABELS:
        return LABELS[key]
    if re.fullmatch(r"[0-9]+k", key):
        return f"{int(key[:-1]) / 1000:g} 兆比特/秒"
    if re.fullmatch(r"[0-9]+p(?:[0-9]+)?", key):
        return key.upper()
    return "画质 " + key.upper()
