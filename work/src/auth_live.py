"""Optional QR-code login helper and session cookie utilities for Bilibili and Douyu."""

import json
import os
import queue
import re
import signal
import sys
import threading
import time
from base64 import urlsafe_b64decode
from contextlib import suppress
from pathlib import Path
from urllib.parse import parse_qsl, unquote, urlsplit

# Isolated mode omits the script directory from sys.path on macOS.
ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from runtime_paths import configure_runtime

configure_runtime(ROOT)

from extra_live import BROWSER_UA

BILI_QR_GENERATE = "https://passport.bilibili.com/x/passport-login/web/qrcode/generate"
BILI_QR_POLL = "https://passport.bilibili.com/x/passport-login/web/qrcode/poll"
BILI_ACCOUNT_INFO = "https://api.bilibili.com/x/member/web/account"
BILI_SPI = "https://api.bilibili.com/x/frontend/finger/spi"

DOUYU_DID_API = "https://passport.douyu.com/lapi/did/api/get"
DOUYU_QR_GENERATE = "https://passport.douyu.com/scan/generateCode"
DOUYU_QR_POLL = "https://passport.douyu.com/japi/scan/auth"
DOUYU_QR_DELETE = "https://passport.douyu.com/scan/deleteCode"
DOUYU_SAFE_AUTH = "https://passport.douyu.com/lapi/passport/iframe/safeAuth"

COOKIE_ATTRS = frozenset(
    {"path", "domain", "expires", "max-age", "samesite", "secure", "httponly", "priority", "partitioned"}
)
COOKIE_NAME_RE = re.compile(r"^[A-Za-z0-9_!#$%&'*+.^`|~-]+$")
# Passport renewal / internal fields must not be forwarded to www.douyu.com play endpoints (triggers HTTP 403).
DOUYU_FORBIDDEN_PLAY_COOKIES = frozenset({"ltp0", "acf_stk", "acf_ccn", "acf_ltkid", "acf_ssid"})
DOUYU_SESSION_KEYS = ("acf_jwt_token", "acf_auth", "dy_auth")
DOUYU_PLAY_ALLOW_KEYS = frozenset(
    {
        "dy_auth",
        "acf_auth",
        "acf_jwt_token",
        "acf_uid",
        "acf_username",
        "acf_nickname",
        "acf_biz",
        "acf_did",
        "dy_did",
    }
)
DOUYU_COOKIE_LIFETIME = 7 * 86400
DOUYU_REFRESH_MARGIN = 86400


def _parse_cookie_pair(piece):
    if "=" not in piece:
        return None
    name, value = piece.split("=", 1)
    name = name.strip()
    value = value.strip()
    if not name or name.lower() in COOKIE_ATTRS or not COOKIE_NAME_RE.match(name):
        return None
    return name, value


def parse_cookie_pairs(cookie):
    """Parse a Cookie header string into ordered (name, value) pairs."""
    if not isinstance(cookie, str):
        return []
    text = re.sub(r"^\s*Cookie:\s*", "", cookie.strip(), flags=re.I)
    return [pair for piece in text.split(";") if (pair := _parse_cookie_pair(piece))]


def cookie_map(cookie):
    return dict(parse_cookie_pairs(cookie))


def cookie_get(cookie, target):
    low = target.lower()
    for name, value in parse_cookie_pairs(cookie):
        if name.lower() == low:
            return value
    return ""


def merge_set_cookies(cookie, set_cookie_headers):
    """Merge Set-Cookie header lines into a Cookie string, respecting cleared values."""
    fields = cookie_map(cookie)
    for line in set_cookie_headers or ():
        if not isinstance(line, str):
            continue
        pair = _parse_cookie_pair(line.split(";", 1)[0])
        if not pair:
            continue
        name, value = pair
        if not value or value.lower() == "deleted":
            fields.pop(name, None)
        else:
            fields[name] = value
    return "; ".join(f"{k}={v}" for k, v in fields.items())


def extract_set_cookies(response):
    """Extract raw Set-Cookie lines from a requests Response (including redirect history)."""
    lines = []
    responses = list(getattr(response, "history", []) or []) + [response]
    for resp in responses:
        raw = getattr(resp, "raw", None)
        headers = getattr(raw, "headers", None)
        if headers is not None and hasattr(headers, "getlist"):
            lines.extend(headers.getlist("Set-Cookie"))
        elif headers is not None and hasattr(headers, "get_all"):
            lines.extend(headers.get_all("Set-Cookie") or ())
        else:
            val = resp.headers.get("Set-Cookie")
            if isinstance(val, list):
                lines.extend(val)
            elif val:
                lines.append(val)
    return lines


def parse_auth(site, raw):
    """Parse stored auth JSON for bili or douyu; returns empty dict on invalid input."""
    if not raw:
        return {}
    if isinstance(raw, dict):
        obj = raw
    elif isinstance(raw, str):
        try:
            obj = json.loads(raw)
        except ValueError:
            return {}
    else:
        return {}
    if not isinstance(obj, dict):
        return {}
    if site == "bili":
        cookie = str(obj.get("cookie") or "").strip()
        if not cookie_get(cookie, "SESSDATA"):
            return {}
        return {
            "cookie": "; ".join(f"{k}={v}" for k, v in parse_cookie_pairs(cookie) if v),
            "name": str(obj.get("name") or "")[:64],
            "saved_at": int(obj.get("saved_at") or 0),
        }
    if site == "douyu":
        cookie = str(obj.get("cookie") or "").strip()
        did = str(obj.get("did") or cookie_get(cookie, "dy_did") or "").strip()
        ltp0 = str(obj.get("ltp0") or cookie_get(cookie, "LTP0") or "").strip()
        clean_cookie = sanitize_douyu_play_cookie(cookie)
        if not douyu_session_token(clean_cookie) and not (did and ltp0):
            return {}
        return {
            "cookie": clean_cookie,
            "did": did,
            "ltp0": ltp0,
            "name": str(obj.get("name") or "")[:64],
            "saved_at": int(obj.get("saved_at") or 0),
        }
    return {}


def bili_cookie_header(auth):
    if not isinstance(auth, dict):
        return ""
    cookie = str(auth.get("cookie") or "")
    return cookie if cookie_get(cookie, "SESSDATA") else ""


def bili_verify_session(http, auth):
    """Return True if Bilibili SESSDATA is valid, False if explicitly rejected, None on network error."""
    cookie = bili_cookie_header(auth)
    if not cookie:
        return False
    try:
        resp = http.get(
            BILI_ACCOUNT_INFO,
            headers={"User-Agent": BROWSER_UA, "Referer": "https://live.bilibili.com/", "Cookie": cookie},
            timeout=6,
        ).json()
        if not isinstance(resp, dict) or "code" not in resp:
            return None
        return resp.get("code") == 0
    except Exception:
        return None


def douyu_session_token(cookie):
    for key in DOUYU_SESSION_KEYS:
        val = cookie_get(cookie, key)
        if val:
            return val
    return ""


def sanitize_douyu_play_cookie(cookie):
    """Keep only safe www.douyu.com session fields, stripping passport renewal tokens."""
    kept = []
    for name, value in parse_cookie_pairs(cookie):
        low = name.lower()
        if low in DOUYU_FORBIDDEN_PLAY_COOKIES or not value:
            continue
        if low in DOUYU_PLAY_ALLOW_KEYS:
            kept.append((name, value))
    return "; ".join(f"{k}={v}" for k, v in kept)


def douyu_cookie_header(auth, fallback_did):
    """Return (did, cookie_header) keeping signer DID aligned with request cookies."""
    auth = auth if isinstance(auth, dict) else {}
    raw_cookie = str(auth.get("cookie") or "")
    did = str(auth.get("did") or cookie_get(raw_cookie, "dy_did") or "").strip()
    if not re.fullmatch(r"[A-Za-z0-9_-]{8,64}", did):
        did = fallback_did
    parts = [f"dy_did={did}", f"acf_did={did}"]
    for name, value in parse_cookie_pairs(sanitize_douyu_play_cookie(raw_cookie)):
        if name.lower() in ("dy_did", "acf_did"):
            continue
        parts.append(f"{name}={value}")
    return did, "; ".join(parts)


def _jwt_exp(token):
    pieces = token.split(".")
    if len(pieces) != 3:
        return 0
    try:
        pad = "=" * (-len(pieces[1]) % 4)
        payload = json.loads(urlsafe_b64decode((pieces[1] + pad).encode("ascii")).decode("utf-8"))
        return int(payload.get("exp") or 0) if isinstance(payload, dict) else 0
    except Exception:
        return 0


def douyu_needs_refresh(auth, now=None):
    if not isinstance(auth, dict):
        return False
    did = str(auth.get("did") or "").strip()
    ltp0 = str(auth.get("ltp0") or "").strip()
    if not (did and ltp0):
        return False
    cookie = str(auth.get("cookie") or "")
    token = douyu_session_token(cookie)
    if not token:
        return True
    now = int(time.time()) if now is None else int(now)
    exp = _jwt_exp(token)
    if exp > 0:
        return now >= exp - DOUYU_REFRESH_MARGIN
    saved_at = int(auth.get("saved_at") or 0)
    if saved_at > 0:
        return now >= saved_at + DOUYU_COOKIE_LIFETIME - DOUYU_REFRESH_MARGIN
    return False


def douyu_refresh_session(http, auth):
    """Renew Douyu web session via passport safeAuth using LTP0 + dy_did. Returns updated auth or None."""
    if not isinstance(auth, dict):
        return None
    did = str(auth.get("did") or "").strip()
    ltp0 = str(auth.get("ltp0") or "").strip()
    if not (did and ltp0):
        return None
    ms = str(int(time.time() * 1000))
    try:
        resp = http.get(
            DOUYU_SAFE_AUTH,
            params={"client_id": "1", "t": ms, "_": ms, "callback": "axiosJsonpCallback"},
            headers={
                "User-Agent": BROWSER_UA,
                "Referer": "https://www.douyu.com/",
                "Origin": "https://www.douyu.com",
                "Cookie": f"dy_did={did}; LTP0={ltp0}",
            },
            timeout=7,
        )
    except Exception:
        return None
    set_cookies = extract_set_cookies(resp)
    if not set_cookies:
        return None
    merged = merge_set_cookies(str(auth.get("cookie") or ""), set_cookies)
    new_ltp0 = cookie_get(merged, "LTP0") or ltp0
    clean_cookie = sanitize_douyu_play_cookie(merged)
    if not douyu_session_token(clean_cookie):
        return None
    nick = unquote(cookie_get(clean_cookie, "acf_nickname") or "") or str(auth.get("name") or "")
    return {
        "cookie": clean_cookie,
        "did": did,
        "ltp0": new_ltp0,
        "name": nick[:64],
        "saved_at": int(time.time()),
    }


def parse_jsonp(text):
    match = re.search(r"\((\{.*\})\)\s*;?\s*$", text.strip(), re.S)
    if not match:
        return json.loads(text)
    return json.loads(match[1])


def is_douyu_callback_url(url):
    parts = urlsplit(str(url or "").strip())
    host = (parts.hostname or "").lower()
    return parts.scheme == "https" and (host == "douyu.com" or host.endswith(".douyu.com"))


def _emit(kind, **fields):
    payload = {"kind": kind}
    for key, val in fields.items():
        payload[key] = str(val)
    print(json.dumps(payload, ensure_ascii=False), flush=True)


def _read_cmds(cmd_queue, stop):
    for line in sys.stdin:
        if len(line) > 4096:
            continue
        with suppress(ValueError):
            obj = json.loads(line)
            if isinstance(obj, dict):
                op = str(obj.get("op") or "")
                if op == "cancel":
                    stop.set()
                cmd_queue.put(op)
    stop.set()


def _poll_cmd(cmd_queue, stop, seconds=None):
    deadline = None if seconds is None else time.monotonic() + seconds
    while not stop.is_set() and (deadline is None or time.monotonic() < deadline):
        timeout = 0.2 if deadline is None else min(0.2, max(0.02, deadline - time.monotonic()))
        try:
            op = cmd_queue.get(timeout=timeout)
            if op == "refresh":
                return "refresh"
            if op == "cancel":
                stop.set()
                return "cancel"
        except queue.Empty:
            pass
    return "cancel" if stop.is_set() else "continue"


def _emit_and_wait(cmd_queue, stop, text, kind="error", **fields):
    _emit(kind, text=text, **fields)
    return _poll_cmd(cmd_queue, stop) == "refresh"


def _run_bili_qr(cmd_queue, stop):
    import requests

    with requests.Session() as session:
        session.headers.update({"User-Agent": BROWSER_UA, "Referer": "https://www.bilibili.com/"})
        while not stop.is_set():
            try:
                resp = session.get(BILI_QR_GENERATE, timeout=8).json()
                data = resp.get("data") if isinstance(resp, dict) else None
                key = str((data or {}).get("qrcode_key") or "").strip()
                url = str((data or {}).get("url") or "").strip()
                if resp.get("code") != 0 or not key or not url.startswith("https://"):
                    raise ValueError("invalid qr response")
            except Exception:
                if not _emit_and_wait(cmd_queue, stop, "获取哔哩哔哩二维码失败，请点击刷新重试。"):
                    return
                continue

            _emit("qr", url=url, text="请使用哔哩哔哩 App 扫码登录")
            scanned_sent = False
            failures = 0
            while not stop.is_set():
                action = _poll_cmd(cmd_queue, stop, 2.0)
                if action == "refresh":
                    break
                if action == "cancel":
                    return
                try:
                    poll_resp = session.get(BILI_QR_POLL, params={"qrcode_key": key}, timeout=8)
                    pj = poll_resp.json()
                    pdata = pj.get("data") if isinstance(pj, dict) else None
                    if not isinstance(pdata, dict) or pj.get("code") != 0:
                        raise ValueError("bad poll response")
                    failures = 0
                except Exception:
                    failures += 1
                    if failures >= 4:
                        if not _emit_and_wait(cmd_queue, stop, "轮询扫码状态失败，请点击刷新重试。"):
                            return
                        break
                    continue

                code = int(pdata.get("code", -1))
                if code == 86101:
                    continue
                if code == 86090:
                    if not scanned_sent:
                        scanned_sent = True
                        _emit("status", state="scanned", text="已扫码，请在哔哩哔哩 App 确认登录")
                    continue
                if code == 86038:
                    if not _emit_and_wait(
                        cmd_queue, stop, "二维码已过期，请点击刷新", kind="status", state="expired"
                    ):
                        return
                    break
                if code == 0:
                    cookie = merge_set_cookies("", extract_set_cookies(poll_resp))
                    # Fallback: Bilibili also places core session fields in data.url query params.
                    done_url = str(pdata.get("url") or "")
                    if done_url and not cookie_get(cookie, "SESSDATA"):
                        pairs = {
                            k: v
                            for k, v in parse_qsl(urlsplit(done_url).query)
                            if k in ("SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid") and v
                        }
                        if pairs:
                            cookie = merge_set_cookies(cookie, [f"{k}={v}" for k, v in pairs.items()])
                    if not cookie_get(cookie, "buvid3"):
                        with suppress(Exception):
                            spi = session.get(BILI_SPI, timeout=5).json().get("data") or {}
                            extras = [
                                f"buvid{idx}={spi[key]}"
                                for idx, key in (("3", "b_3"), ("4", "b_4"))
                                if spi.get(key)
                            ]
                            if extras:
                                cookie = merge_set_cookies(cookie, extras)
                    if not cookie_get(cookie, "SESSDATA"):
                        if not _emit_and_wait(cmd_queue, stop, "未收到登录凭据，请点击刷新重试。"):
                            return
                        break
                    uname = ""
                    with suppress(Exception):
                        acct = session.get(
                            BILI_ACCOUNT_INFO,
                            headers={"Cookie": cookie, "Referer": "https://live.bilibili.com/"},
                            timeout=6,
                        ).json()
                        if acct.get("code") == 0:
                            uname = str((acct.get("data") or {}).get("uname") or "").strip()[:64]
                    saved = {"cookie": cookie, "name": uname, "saved_at": int(time.time())}
                    _emit("done", payload=json.dumps(saved, ensure_ascii=False), name=uname)
                    return
                if not _emit_and_wait(cmd_queue, stop, "登录状态异常，请点击刷新重试。"):
                    return
                break


def _douyu_delete_qr(session, code):
    if not code:
        return
    with suppress(Exception):
        session.post(
            DOUYU_QR_DELETE,
            data={"code": code},
            headers={
                "Referer": "https://passport.douyu.com/member/login",
                "Origin": "https://passport.douyu.com",
                "X-Requested-With": "XMLHttpRequest",
            },
            timeout=2,
        )


def _run_douyu_qr(cmd_queue, stop):
    import requests

    with requests.Session() as session:
        session.headers.update(
            {
                "User-Agent": BROWSER_UA,
                "Referer": "https://passport.douyu.com/member/login",
                "Origin": "https://passport.douyu.com",
            }
        )
        did = os.urandom(16).hex()
        with suppress(Exception):
            r_did = session.get(DOUYU_DID_API, params={"client_id": "1", "callback": "cb"}, timeout=6)
            parsed = parse_jsonp(r_did.text)
            got = str((parsed.get("data") or {}).get("did") or "").strip()
            if re.fullmatch(r"[A-Za-z0-9_-]{8,64}", got):
                did = got
        session.cookies.set("dy_did", did, domain=".douyu.com")
        session.cookies.set("acf_did", did, domain=".douyu.com")

        active_code = ""
        try:
            while not stop.is_set():
                if active_code:
                    _douyu_delete_qr(session, active_code)
                    active_code = ""
                try:
                    resp = session.post(
                        DOUYU_QR_GENERATE,
                        data={"client_id": "1"},
                        headers={"X-Requested-With": "XMLHttpRequest"},
                        timeout=8,
                    ).json()
                    data = resp.get("data") if isinstance(resp, dict) else None
                    code = str((data or {}).get("code") or "").strip()
                    url = str((data or {}).get("url") or "").strip()
                    expire = int((data or {}).get("expire") or 300)
                    if resp.get("error") != 0 or not code or not url.startswith("https://"):
                        raise ValueError("invalid douyu qr response")
                    active_code = code
                except Exception:
                    if not _emit_and_wait(cmd_queue, stop, "获取斗鱼二维码失败，请点击刷新重试。"):
                        return
                    continue

                _emit("qr", url=url, text="请使用斗鱼 App 扫码登录")
                scanned_sent = False
                failures = 0
                expires_at = time.monotonic() + max(60, min(expire, 600))
                while not stop.is_set():
                    action = _poll_cmd(cmd_queue, stop, 1.5)
                    if action == "refresh":
                        break
                    if action == "cancel":
                        return
                    if time.monotonic() >= expires_at:
                        if not _emit_and_wait(
                            cmd_queue, stop, "二维码已过期，请点击刷新", kind="status", state="expired"
                        ):
                            return
                        break
                    try:
                        poll_resp = session.get(
                            DOUYU_QR_POLL,
                            params={"time": str(int(time.time() * 1000)), "code": code},
                            headers={"X-Requested-With": "XMLHttpRequest"},
                            timeout=8,
                        ).json()
                        if not isinstance(poll_resp, dict) or "error" not in poll_resp:
                            raise ValueError("bad douyu poll response")
                        failures = 0
                    except Exception:
                        failures += 1
                        if failures >= 4:
                            if not _emit_and_wait(cmd_queue, stop, "轮询扫码状态失败，请点击刷新重试。"):
                                return
                            break
                        continue

                    err = int(poll_resp.get("error", -2))
                    if err == -2:
                        continue
                    if err == 1:
                        if not scanned_sent:
                            scanned_sent = True
                            _emit("status", state="scanned", text="已扫码，请在斗鱼 App 确认登录")
                        continue
                    if err == -1:
                        active_code = ""
                        if not _emit_and_wait(
                            cmd_queue, stop, "二维码已过期，请点击刷新", kind="status", state="expired"
                        ):
                            return
                        break
                    if err == 0:
                        active_code = ""
                        cb_url = str((poll_resp.get("data") or {}).get("url") or "").strip()
                        if not is_douyu_callback_url(cb_url):
                            if not _emit_and_wait(cmd_queue, stop, "登录回调地址异常，请点击刷新重试。"):
                                return
                            break
                        try:
                            cb_resp = session.get(
                                cb_url,
                                params={"callback": "appClient_json_callback"},
                                timeout=8,
                            )
                            all_cookies = merge_set_cookies("", extract_set_cookies(cb_resp))
                            # Also capture any cookies already populated on the session jar.
                            jar_lines = [f"{c.name}={c.value}" for c in session.cookies if c.value]
                            all_cookies = merge_set_cookies(all_cookies, jar_lines)
                        except Exception:
                            if not _emit_and_wait(cmd_queue, stop, "完成斗鱼登录失败，请点击刷新重试。"):
                                return
                            break

                        final_did = cookie_get(all_cookies, "dy_did") or did
                        ltp0 = cookie_get(all_cookies, "LTP0")
                        play_cookie = sanitize_douyu_play_cookie(all_cookies)
                        nick = unquote(cookie_get(play_cookie, "acf_nickname") or "")
                        saved = {
                            "cookie": play_cookie,
                            "did": final_did,
                            "ltp0": ltp0,
                            "name": nick[:64],
                            "saved_at": int(time.time()),
                        }
                        # If the passport callback only issued LTP0, exchange it for www.douyu.com dy_auth now.
                        if not douyu_session_token(saved["cookie"]) and saved["ltp0"]:
                            renewed = douyu_refresh_session(session, saved)
                            if renewed:
                                saved = renewed
                        if not douyu_session_token(saved["cookie"]):
                            if not _emit_and_wait(cmd_queue, stop, "未获取到斗鱼登录会话，请点击刷新重试。"):
                                return
                            break
                        _emit("done", payload=json.dumps(saved, ensure_ascii=False), name=saved["name"])
                        return
                    if not _emit_and_wait(cmd_queue, stop, "登录状态异常，请点击刷新重试。"):
                        return
                    break
        finally:
            if active_code:
                _douyu_delete_qr(session, active_code)


def main():
    stop = threading.Event()
    signal.signal(signal.SIGTERM, lambda *_: stop.set())
    signal.signal(signal.SIGINT, lambda *_: stop.set())
    site = sys.argv[1] if len(sys.argv) > 1 else ""
    if site not in ("bili", "douyu"):
        _emit("error", text="该平台不支持扫码登录。")
        return
    cmd_queue = queue.Queue()
    threading.Thread(target=_read_cmds, args=(cmd_queue, stop), daemon=True).start()
    if site == "bili":
        _run_bili_qr(cmd_queue, stop)
    else:
        _run_douyu_qr(cmd_queue, stop)


if __name__ == "__main__":
    main()
