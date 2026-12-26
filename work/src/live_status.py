"""Check public room pages without opening media streams or chat."""

import json
import re
import sys
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

# Isolated mode omits the script directory from sys.path on macOS.
ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from runtime_paths import configure_runtime

configure_runtime(ROOT)

from streamlink.plugins.douyin import Douyin
from streamlink.plugins.huya import Huya

from extra_live import check_extra, metadata_session
from quality import douyin_status, huya_status
from room_links import BASE, douyin_room, normalize


def check(address, with_author=False):
    site, rid = normalize(address, "dy")
    if site == "dy" and re.fullmatch(r"\d{19}", rid):
        room = douyin_room(rid)
        state = {2: "live", 4: "offline"}.get(room.get("status"), "unknown")
        return (state, (room.get("owner") or {}).get("nickname")) if with_author else state
    with metadata_session(7) as session:
        if site in ("douyu", "bili", "ks"):
            return check_extra(site, rid, session, with_author=with_author)
        plugin, parse = (Huya, huya_status) if site == "hy" else (Douyin, douyin_status)
        result = "unknown"

        def read(response, *args, **kwargs):
            nonlocal result
            if response.status_code == 200 and not kwargs.get("stream"):
                result = parse(response.text)

        session.http.hooks["response"].append(read)
        # A page may have a valid status even when the plugin finds no streams.
        resolver = plugin(session, BASE[site] + rid)
        try:
            choices = resolver.streams()
        except Exception:
            choices = None
        if result == "unknown" and choices:
            result = "live"
        return (result, resolver.author) if with_author else result


def main():
    addresses = json.load(sys.stdin)
    with_author = "--with-author" in sys.argv[1:]
    with ThreadPoolExecutor(max_workers=3) as pool:
        jobs = {pool.submit(check, link, with_author): link for link in dict.fromkeys(addresses)}
        for job in as_completed(jobs):
            try:
                state, author = job.result() if with_author else (job.result(), "")
            except Exception:
                state, author = "unknown", ""
            row = [jobs[job], state]
            if with_author:
                row.append(str(author or "").strip()[:80])
            print(json.dumps(row), flush=True)


if __name__ == "__main__":
    main()
