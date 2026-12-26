import asyncio
import sys
import threading
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

test_paths = ["work/src"]
if sys.platform == "darwin":
    test_paths.append(str(Path(sys.executable).resolve().parents[2] / "vendor"))
sys.path[:0] = test_paths
from chat_live import (
    DouyuChat,
    _serve_binary_ws,
    bili_decode_event,
    bili_pack,
    bili_unpack_packets,
    bili_wbi_sign,
    brotli_compress,
    douyu_packet,
    douyu_ssl_context,
    douyin_decode_pushframe,
    douyin_encode_pushframe,
    douyin_xbogus,
    ks_parse_feed_payload,
)
from extra_live import BASE, check_extra
from quality import short_name
from bridge import normalize

for tag, url in BASE.items():
    assert normalize(url + "123456", tag) == (tag, "123456")
for n, out in [
    ("原画60", "原画"),
    ("原画1080P60", "原画"),
    ("超清 1280×720", "超清"),
    ("蓝光4M", "蓝光4M"),
    ("1080P", "原画"),
    ("原画 60帧", "原画"),
]:
    assert short_name(n) == out, (n, short_name(n))
assert (
    DouyuChat.decode_msg(douyu_packet("type@=chatmsg/nn@=小云/txt@=好看@S加油/"))[0]["content"]
    == "好看/加油"
)


class Stub:
    def __init__(self, room):
        self.room = room
        self.http = self

    def get(self, *a, **kw):
        return self

    def json(self):
        return self.room


for status, out in [(1, "live"), (2, "replay"), (0, "offline")]:
    assert check_extra("bili", "6", Stub({"data": {"live_status": status}})) == out
    details = {"short_id": 6, "uname": "测试主播", "live_status": status}
    lookup = Stub({"data": {"by_room_ids": {"60006": details}}})
    assert check_extra("bili", "6", lookup, with_author=True) == (out, "测试主播")
for status, loop, out in [(1, 0, "live"), (1, 1, "replay"), (2, 0, "offline")]:
    assert (
        check_extra("douyu", "6", Stub({"room": {"room_id": 6, "show_status": status, "videoLoop": loop}}))
        == out
    )
for living, out in [(True, "live"), (False, "offline")]:
    obj = {
        "data": {
            "result": 1,
            "liveStream": {"playUrls": [{}]} if living else {},
            "author": {"id": "sample", "living": living, "name": "测试主播"},
        }
    }
    assert check_extra("ks", "sample", Stub(obj)) == out
    assert check_extra("ks", "sample", Stub(obj), with_author=True) == (out, "测试主播")
assert check_extra("ks", "sample", Stub({"error_msg": "请稍后重试"})) == "unknown"
print("URLs, quality names, Douyu chat, live, offline, replay and unknown states passed")
from quality import frames, RoomInfo
from live_status import douyin_status, huya_status
import bridge, json

assert bridge.notice.__name__ == "notice"
assert huya_status('TT_ROOM_DATA = {"isOn":true,"isReplay":true}') == "replay"
dy_pages = {}
for state, expected in [(2, "live"), ("2", "live"), (4, "offline"), (None, "unknown")]:
    info = {"room": {"status": state}}
    value = "1:" + json.dumps([{"state": {"streamStore": {}, "roomStore": {"roomInfo": info}}}])
    html = "self.__pace_f.push([1," + json.dumps(value) + "])"
    dy_pages[state] = html
    assert douyin_status(html) == expected
    assert ("room" in frames(html)) == (expected == "live")

dy_off_info = RoomInfo("dy")
dy_off_info.douyin(dy_pages[4])
assert dy_off_info.offline and not dy_off_info.extra
for page in (dy_pages[4] + dy_pages[2], dy_pages[2] + dy_pages[4]):
    mixed = RoomInfo("dy")
    mixed.douyin(page)
    assert douyin_status(page) == "live" and not mixed.offline and "room" in frames(page)

import quality
import stream_routes

calls = []


def fail(candidate):
    calls.append(candidate.stream)
    raise ValueError


groups = {"high": list(range(4)), "low": list(range(4, 8))}
with (
    patch.object(quality, "menu", return_value=(RoomInfo("dy"), groups, {})),
    patch.object(bridge, "first_key", side_effect=fail),
    patch.object(bridge, "send"),
):
    for strict, expected in [(True, [4, 5, 6]), (False, [4, 5, 6, 0, 1])]:
        calls.clear()
        try:
            bridge.resolve("dy", "1", BASE["dy"] + "1", "", "low", strict)
        except ValueError:
            pass
        assert calls == expected, calls
print("Page parsing, query isolation and quality retry order passed")

from extra_live import (
    douyu_groups,
    douyu_mobile_rid,
    douyu_play_url,
    douyu_room,
    ks_groups,
    ks_is_media_url,
    ks_room,
    parse_js_object,
)
from streamlink import Streamlink

for raw, site, expected in [
    ("https://www.douyu.com/topic/LPL?rid=288016&dyshid=1", "douyu", ("douyu", "288016")),
    ("https://www.douyu.com/topic/288016", "douyu", ("douyu", "288016")),
    ("https://www.douyu.com/beta/288016", "douyu", ("douyu", "288016")),
    ("https://m.douyu.com/room/share/288016", "douyu", ("douyu", "288016")),
    ("https://live.kuaishou.cn/u/sample_1", "ks", ("ks", "sample_1")),
    ("https://c.kuaishou.com/fw/live/sample_1?ref=1", "ks", ("ks", "sample_1")),
    ("https://livev.m.chenzhongtech.com/fw/live/sample_1", "ks", ("ks", "sample_1")),
]:
    assert normalize(raw, site) == expected, (raw, normalize(raw, site))
for bad, site in [
    ("https://www.douyu.com/topic/LPL?rid=bad/id", "douyu"),
    ("https://www.douyu.com/directory/all", "douyu"),
    ("https://live.kuaishou.com/directory/all", "ks"),
]:
    try:
        normalize(bad, site)
    except ValueError:
        pass
    else:
        raise AssertionError(f"Expected ValueError for {bad}")

vike_ok = (
    '<script id="vike_pageContext" type="application/json">'
    '{"pageProps":{"room":{"roomInfo":{"roomInfo":{"rid":6979222,"vipId":6657}}}}}</script>'
)
vike_empty = '<script id="vike_pageContext" type="application/json">{"pageProps":{"room":{}}}</script>'
assert douyu_mobile_rid(vike_ok) == "6979222"
assert douyu_mobile_rid(vike_empty) == ""


class FakeResp:
    def __init__(self, payload=None, text="", headers=None):
        self._payload = payload
        self.text = text
        self.headers = headers or {}

    def json(self):
        if self._payload is None:
            raise ValueError("not json")
        return self._payload


class DouyuStub:
    def __init__(self):
        self.http = self

    def get(self, url, **kw):
        if url.endswith("/betard/6657"):
            return FakeResp(text="<html>hint</html>")
        if url == "https://m.douyu.com/6657":
            return FakeResp(text=vike_ok)
        if url.endswith("/betard/6979222"):
            return FakeResp({"room": {"room_id": 6979222, "show_status": 1, "videoLoop": 0}})
        if "getEncryption" in url:
            return FakeResp(
                {
                    "error": 0,
                    "data": {
                        "key": "k",
                        "rand_str": "r",
                        "enc_time": 2,
                        "enc_data": "e",
                        "is_special": 0,
                    },
                },
                headers={"date": "Sun, 13 Dec 2026 12:00:00 GMT"},
            )
        raise AssertionError(url)

    def post(self, url, data=None, **kw):
        rate = int(data["rate"])
        cdn = data["cdn"] or "hw-h5"
        ack = 4 if rate in (0, 8, 4) else rate
        multirates = [
            {"name": "原画1080P60", "rate": 0, "bit": 10000},
            {"name": "蓝光8M", "rate": 8, "bit": 8000},
            {"name": "蓝光4M", "rate": 4, "bit": 4000},
            {"name": "超清", "rate": 3, "bit": 2000},
        ]
        return FakeResp(
            {
                "error": 0,
                "data": {
                    "rate": ack,
                    "rtmp_cdn": cdn,
                    "rtmp_url": f"https://{cdn}.example.invalid/live",
                    "rtmp_live": f"room_{ack}.flv?token=1&amp;a=2",
                    "cdnsWithName": [{"cdn": "hw-h5"}, {"cdn": "hs-h5"}],
                    "multirates": multirates,
                },
            }
        )

    def mount(self, *a, **kw):
        pass


assert douyu_room(DouyuStub(), "6657")[0] == "6979222"
assert check_extra("douyu", "6657", DouyuStub()) == "live"
assert (
    douyu_play_url(
        {
            "rtmp_url": "https://cdn.example.invalid/live",
            "rtmp_live": "https://direct.example.invalid/live/1.flv?expire=300&amp;fcdn=ws",
        }
    )
    == "https://direct.example.invalid/live/1.flv?expire=300&fcdn=ws&expire=0"
)
sl_session = Streamlink({"http-timeout": 5}, plugins_builtin=False)
dy_stub = DouyuStub()
dy_info = RoomInfo("douyu")
with (
    patch.object(sl_session.http, "get", side_effect=dy_stub.get),
    patch.object(sl_session.http, "post", side_effect=dy_stub.post),
    patch.object(sl_session.http, "mount"),
):
    dy_groups = douyu_groups(sl_session, "6979222", dy_info, "")
assert list(dy_groups) == ["4", "3"], list(dy_groups)
assert len(dy_groups["4"]) == 2
assert dy_info.options(dy_groups) == [["4", "蓝光4M"], ["3", "超清"]]

js_sample = (
    'window.__INITIAL_STATE__={"a":undefined,"b":[undefined,1],'
    '"text":"keep undefined \\"quoted\\"","nested":{"x":undefined}}; (function(){})()'
)
parsed = parse_js_object(js_sample, js_sample.index("{"))
assert parsed["a"] is None and parsed["b"] == [None, 1]
assert parsed["text"] == 'keep undefined "quoted"' and parsed["nested"]["x"] is None
assert not ks_is_media_url("https://m.gifshow.com/fw/live/undefined")
assert ks_is_media_url("https://pull.example.invalid/live/1.flv")


class KsPageStub:
    def __init__(self, living=True, author_id="ks1"):
        self.http = self
        self.living = living
        self.author_id = author_id

    def get(self, url, **kw):
        if "/u/" in url:
            state = (
                'window.__INITIAL_STATE__={"undef":undefined,"liveroom":{"playList":[{'
                f'"author":{{"id":"{self.author_id}","name":"测试主播","description":"标题\\n行二"}},'
                f'"isLiving":{"true" if self.living else "false"},'
                '"liveStream":{"caption":"","playUrls":{'
                '"h264":{"adaptationSet":{"representation":['
                '{"qualityType":"HIGH","name":"超清","level":50,"url":"https://cdn1.example.invalid/h.flv"}'
                ']}},'
                '"hevc":{"adaptationSet":{"representation":['
                '{"qualityType":"HIGH","name":"超清","level":50,'
                '"url":"https://cdn2.example.invalid/h265.flv"},'
                '{"qualityType":"BLUE_RAY","name":"蓝光 质臻","level":130,'
                '"url":"https://cdn2.example.invalid/br.flv"}'
                ']}}}}}]}};'
            )
            return FakeResp(text=state)
        return FakeResp(
            {
                "data": {
                    "result": 2,
                    "liveStream": {
                        "playUrls": {"h264": {}, "hevc": {}},
                        "url": "https://m.gifshow.com/fw/live/undefined",
                    },
                }
            }
        )


assert ks_room(KsPageStub(True), "ks1")[0] == "live"
assert ks_room(KsPageStub(False), "ks1")[0] == "offline"
assert ks_room(KsPageStub(True, "other"), "ks1")[0] == "unknown"
ks_session = Streamlink({"http-timeout": 5}, plugins_builtin=False)
ks_stub = KsPageStub(True)
ks_info = RoomInfo("ks")
with patch.object(ks_session.http, "get", side_effect=ks_stub.get):
    ks_map = ks_groups(ks_session, "ks1", ks_info)
assert list(ks_map) == ["BLUE_RAY", "HIGH"], list(ks_map)
assert len(ks_map["HIGH"]) == 2
assert ks_info.author == "测试主播" and ks_info.title == "标题 行二"
print("Douyu vanity ID, acknowledged rate dedup, Kuaishou JS state and URL rules passed")

import gzip
import ssl
import zlib
from chat_live import _pb_field_bytes, _pb_field_varint

# Douyu chat: room_id isolation, SuperChat comm_chatmsg, and TLSv1.2 verification settings.
assert (
    DouyuChat.decode_msg(douyu_packet("type@=chatmsg/rid@=999/nn@=小云/txt@=忽略/"), room_id="100")
    == []
)
assert (
    DouyuChat.decode_msg(
        douyu_packet("type@=comm_chatmsg/chatmsg@=nn@A=星河@Stxt@A=醒目@AS留言@S/"), room_id=""
    )[0]
    == {"msg_type": "danmaku", "name": "星河", "content": "醒目/留言"}
)
dy_ctx = douyu_ssl_context()
assert dy_ctx.maximum_version == ssl.TLSVersion.TLSv1_2
assert dy_ctx.verify_mode == ssl.CERT_REQUIRED and dy_ctx.check_hostname is True

# Bilibili chat: WBI signing, zlib + macOS libcompression Brotli frames, DANMU_MSG, SC, and ack.
wbi = bili_wbi_sign({"id": "6", "type": "0", "note": "a!b'c"}, "0" * 32, "1" * 32, now=1700000000)
assert len(wbi["w_rid"]) == 32 and wbi["wts"] == "1700000000"
dm_body = json.dumps(
    {
        "cmd": "DANMU_MSG:4:0:2:2:2:0",
        "info": [
            [0] * 15 + [{"user": {"base": {"name": "星***"}}}],
            "测试弹幕",
            [0, "星***"],
        ],
        "p_is_ack": True,
        "msg_id": "m1",
        "p_msg_type": 1,
    }
).encode("utf-8")
sc_body = json.dumps(
    {"cmd": "SUPER_CHAT_MESSAGE", "data": {"user_info": {"uname": "月光"}, "message": "加油"}}
).encode("utf-8")
inner_stream = bili_pack(dm_body, 5, 0) + bili_pack(sc_body, 5, 0)
for ver, compressed in ((2, zlib.compress(inner_stream)), (3, brotli_compress(inner_stream))):
    unpacked = bili_unpack_packets(bili_pack(compressed, 5, ver))
    assert len(unpacked) == 2
    msgs0, ack0 = bili_decode_event(unpacked[0][1])
    msgs1, ack1 = bili_decode_event(unpacked[1][1])
    assert msgs0 == [("星***", "测试弹幕")]
    assert ack0 == {"msg_id": "m1", "cmd": "DANMU_MSG:4:0:2:2:2:0", "p_msg_type": 1}
    assert msgs1 == [("月光", "加油")] and ack1 is None

# Kuaishou mobile feed: double-JSON unwrap, cursor, pull delay clamp, comment extraction.
ks_inner = json.dumps(
    {
        "result": 1,
        "cursor": "cur_2",
        "pullCycleSeconds": 30,
        "liveStreamFeeds": [
            {"id": "f1", "type": "like", "content": "ignored"},
            {"id": "f2", "type": "comment", "author": {"userName": "小南", "userId": "u1"}, "content": "好看"},
            {"id": "f3", "type": "comment", "author": {"userName": "小南", "userId": "u1"}, "content": "好看"},
        ],
    }
)
ks_cur, ks_delay, ks_msgs = ks_parse_feed_payload(json.dumps(ks_inner))
assert ks_cur == "cur_2" and ks_delay == 10
assert [(n, t) for _, n, t in ks_msgs] == [("小南", "好看"), ("小南", "好看")]
assert ks_msgs[0][0] != ks_msgs[1][0]

# Douyin chat: X-Bogus signature and PushFrame/Response/ChatMessage protobuf + gzip + ack.
sig1 = douyin_xbogus("a" * 32, counter=1, rand1=7, rand2=13)
sig2 = douyin_xbogus("a" * 32, counter=1, rand1=7, rand2=13)
assert len(sig1) == 16 and sig1 == sig2
dy_common = _pb_field_varint(3, 7300000000000000001)
dy_user = _pb_field_bytes(3, "晴空".encode("utf-8"))
dy_chat = _pb_field_bytes(1, dy_common) + _pb_field_bytes(2, dy_user) + _pb_field_bytes(3, "晚上好".encode("utf-8"))
dy_msg = _pb_field_bytes(1, b"WebcastChatMessage") + _pb_field_bytes(2, dy_chat)
dy_resp = _pb_field_bytes(1, dy_msg) + _pb_field_bytes(5, b"ext_1") + _pb_field_varint(9, 1)
dy_frame = (
    _pb_field_varint(2, 42)
    + _pb_field_bytes(6, b"gzip")
    + _pb_field_bytes(8, gzip.compress(dy_resp))
)
dy_chats, dy_ack = douyin_decode_pushframe(dy_frame, expected_room_id="7300000000000000001")
assert dy_chats == [("晴空", "晚上好")]
assert dy_ack == douyin_encode_pushframe("ack", 42, b"ext_1")
assert douyin_decode_pushframe(dy_frame, expected_room_id="7300000000000000002")[0] == []
print("Five-platform chat codecs (Douyu, Bilibili zlib+Brotli, Kuaishou feed, Douyin X-Bogus+PB) passed")

# Concurrent startup import regression: chat_live and streamlink must never deadlock across threads.
import subprocess

race_check = subprocess.run(
    [
        sys.executable,
        "-I",
        "-B",
        "-S",
        "-c",
        (
            "import sys, threading\n"
            f"sys.path[:0] = {test_paths!r}\n"
            "errors = []\n"
            "b = threading.Barrier(2)\n"
            "def t1():\n"
            "    try:\n"
            "        b.wait(); import chat_live\n"
            "    except Exception as e:\n"
            "        errors.append(repr(e))\n"
            "def t2():\n"
            "    try:\n"
            "        b.wait(); from streamlink import Streamlink\n"
            "    except Exception as e:\n"
            "        errors.append(repr(e))\n"
            "th = [threading.Thread(target=t1), threading.Thread(target=t2)]\n"
            "[t.start() for t in th]; [t.join() for t in th]\n"
            "assert not errors, errors\n"
        ),
    ],
    check=False,
    capture_output=True,
    text=True,
)
assert race_check.returncode == 0, race_check.stderr
print("Concurrent chat_live + streamlink import race check passed")

import base64
from streamlink.stream.hls import HLSStream
from streamlink.stream.http import HTTPStream

# Douyin quality fixes: ao/only_audio filtering, semantic rank tie-break, path dedup, HLS fallback,
# duplicate label disambiguation, and 19-digit reflow multi-quality extraction.
hd_profile = dict(resolution="1920x1080", vcodec="avc", fps=60)
dy_stream_data = json.dumps(
    {
        "data": {
            "origin": {
                "main": {
                    "flv": "https://cdn1.example.invalid/stage/stream-1.flv?k=1",
                    "sdk_params": json.dumps({"resolution": "2560x1440", "vbitrate": 8000}),
                }
            },
            "uhd": {
                "main": {
                    "flv": "https://cdn2.example.invalid/stage/stream-1.flv?k=2",
                    "sdk_params": json.dumps({"resolution": "2560x1440", "vbitrate": 8000}),
                }
            },
            "hd": {
                "main": {
                    "flv": "https://cdn1.example.invalid/stage/stream-1_hd.flv",
                    "sdk_params": json.dumps(dict(hd_profile, vbitrate=4500)),
                },
                "backup": {
                    "flv": "https://cdn2.example.invalid/stage/stream-1_hd.flv",
                    "sdk_params": json.dumps(dict(hd_profile, vbitrate=4000)),
                },
            },
            "sd": {
                "main": {
                    "flv": "",
                    "hls": "https://cdn1.example.invalid/stage/stream-1_sd.m3u8",
                    "sdk_params": json.dumps({"resolution": "1280x720", "vbitrate": 2000}),
                }
            },
            "ao": {
                "main": {
                    "flv": "https://cdn1.example.invalid/stage/stream-1_ao.flv?only_audio=1",
                    "sdk_params": json.dumps({"only_audio": 1}),
                }
            },
            "ld": {
                "main": {
                    "flv": "https://cdn1.example.invalid/stage/stream-1_ld.flv",
                    "sdk_params": json.dumps({"only_audio": "1"}),
                }
            },
        }
    }
)
dy_reflow_room = {
    "id_str": "7300000000000000001",
    "status": 2,
    "title": "测试直播",
    "owner": {"nickname": "测试主播"},
    "stream_url": {
        "rtmp_pull_url": "https://cdn1.example.invalid/stage/fallback.flv",
        "live_core_sdk_data": {
            "pull_data": {
                "stream_data": dy_stream_data,
                "options": {
                    "qualities": [
                        {"sdk_key": "hd", "name": "原画 1080P60", "level": 4, "v_bit_rate": 4500000, "disable": 0},
                        {"sdk_key": "origin", "name": "原画 2K60", "level": 4, "v_bit_rate": 4025344, "disable": 0},
                        {"sdk_key": "uhd", "name": "蓝光", "level": 4, "v_bit_rate": 8000000, "disable": 0},
                        {"sdk_key": "sd", "name": "超清", "level": 2, "v_bit_rate": 2000000, "disable": 0},
                        {"sdk_key": "ao", "name": "仅音频", "level": 1, "v_bit_rate": 128000, "disable": 0},
                        {"sdk_key": "ld", "name": "标清", "level": 1, "v_bit_rate": 128000, "disable": 0},
                    ]
                },
            }
        },
    },
}
dy_q = RoomInfo("dy")
dy_q.douyin_room_data(dy_reflow_room)
dy_streams = dy_q.streams(sl_session, {})
assert list(dy_streams) == ["origin", "hd", "sd"], list(dy_streams)
assert isinstance(dy_streams["origin"][0], HTTPStream)
assert isinstance(dy_streams["sd"][0], HLSStream)
assert dy_q.options(dy_streams) == [
    ["origin", "原画 2K60"],
    ["hd", "原画 1080P60"],
    ["sd", "超清"],
], dy_q.options(dy_streams)

dy_offline = RoomInfo("dy")
dy_offline.douyin_room_data({**dy_reflow_room, "status": 4})
assert dy_offline.streams(sl_session, {}) == {}

# Identical raw labels disambiguate via resolution detail metadata.
dy_same = RoomInfo("dy")
dy_same.names = {"origin": "原画", "hd": "原画"}
dy_same.detail = {"origin": {"resolution": "2560x1440"}, "hd": {"resolution": "1920x1080"}}
assert dy_same.options(["origin", "hd"]) == [["origin", "原画 1440P"], ["hd", "原画 1080P"]]

# 19-digit Douyin reflow share link keeps multi-tier qualities in bridge.resolve().
with (
    patch.object(bridge, "douyin_room", return_value=dy_reflow_room),
    patch.object(bridge, "first_key", return_value=(None, None, b"FLV", None)),
    patch.object(bridge, "send"),
):
    r_key, r_opts, _ = bridge.resolve("dy", "", "", "7300000000000000001", "hd", True)
assert r_key == "hd"
assert [k for k, _ in r_opts] == ["origin", "hd", "sd"]

# Huya quality fixes: Base64 hyPlayerConfig.stream parsing + HDR/4K abnormal tier filtering.
hy_b64_payload = base64.b64encode(
    json.dumps(
        {
            "vMultiStreamInfo": [
                {"sDisplayName": "蓝光50M HDR", "iBitRate": 0},
                {"sDisplayName": "蓝光50M", "iBitRate": 0},
                {"sDisplayName": "4K", "iBitRate": 25000},
                {"sDisplayName": "蓝光8M", "iBitRate": 8000},
                {"sDisplayName": "超清", "iBitRate": 2000},
            ]
        }
    ).encode("utf-8")
).decode("ascii")
hy_html_b64 = f'<script>var hyPlayerConfig = {{"stream": "{hy_b64_payload}"}};</script>'
hy_info = RoomInfo("hy")
hy_info.huya(hy_html_b64)
assert hy_info.names["source"] == "蓝光50M", hy_info.names
assert hy_info.names["8000k"] == "蓝光8M"
assert hy_info.skip_keys == {"25000k"}
hy_legacy = {
    "al_2000k": HTTPStream(sl_session, "https://cdn.example.invalid/2000.flv"),
    "al_8000k": HTTPStream(sl_session, "https://cdn.example.invalid/8000.flv"),
    "al_25000k": HTTPStream(sl_session, "https://cdn.example.invalid/4k.flv"),
    "al_source": HTTPStream(sl_session, "https://cdn.example.invalid/src.flv"),
}
hy_groups = hy_info.streams(sl_session, hy_legacy)
assert list(hy_groups) == ["source", "8000k", "2000k"], list(hy_groups)
assert hy_info.options(hy_groups) == [["source", "蓝光50M"], ["8000k", "蓝光8M"], ["2000k", "超清"]]

# Huya room with only a 4K tier must not be emptied out.
hy_only_4k = RoomInfo("hy")
hy_only_4k.huya('<script>var hyPlayerConfig = {"stream": {"vMultiStreamInfo": [{"sDisplayName": "4K", "iBitRate": 0}]}};</script>')
assert list(hy_only_4k.streams(sl_session, {"al_source": hy_legacy["al_source"]})) == ["source"]
print("Douyin and Huya quality parsing, filtering, disambiguation and reflow checks passed")

import time
from auth_live import (
    bili_cookie_header,
    douyu_cookie_header,
    douyu_needs_refresh,
    douyu_refresh_session,
    is_douyu_callback_url,
    merge_set_cookies,
    parse_auth,
    parse_jsonp,
    sanitize_douyu_play_cookie,
)
from extra_live import _bili_room_metadata, bili_groups

# Auth cookie sanitization, Douyu LTP0 isolation, callback validation, and silent safeAuth renewal.
assert parse_auth("bili", json.dumps({"cookie": "SESSDATA=abc; DedeUserID=1", "name": "小云"}))["name"] == "小云"
assert parse_auth("bili", json.dumps({"cookie": "buvid3=only"})) == {}
assert bili_cookie_header({"cookie": "SESSDATA=abc; bili_jct=def"}) == "SESSDATA=abc; bili_jct=def"
dy_auth_raw = json.dumps(
    {
        "cookie": "dy_auth=tok1; LTP0=secret_ltp0; acf_stk=bad; dy_did=1234567890abcdef",
        "did": "1234567890abcdef",
        "ltp0": "secret_ltp0",
        "name": "鱼友",
        "saved_at": 1700000000,
    }
)
dy_parsed = parse_auth("douyu", dy_auth_raw)
assert dy_parsed["did"] == "1234567890abcdef" and dy_parsed["ltp0"] == "secret_ltp0"
assert "LTP0" not in dy_parsed["cookie"] and "acf_stk" not in dy_parsed["cookie"]
did_out, hdr_out = douyu_cookie_header(dy_parsed, "fallback00000000")
assert did_out == "1234567890abcdef"
assert "dy_did=1234567890abcdef" in hdr_out and "dy_auth=tok1" in hdr_out and "LTP0" not in hdr_out
assert sanitize_douyu_play_cookie("dy_auth=a; acf_ccn=b; LTP0=c; acf_uid=9") == "dy_auth=a; acf_uid=9"
assert is_douyu_callback_url("https://passport.douyu.com/scan/cb?x=1")
assert not is_douyu_callback_url("http://passport.douyu.com/scan/cb")
assert not is_douyu_callback_url("https://evil.example.invalid/scan/cb")
assert parse_jsonp('cb({"error":0,"data":{"did":"abcd1234"}});')["data"]["did"] == "abcd1234"
assert merge_set_cookies("a=1; b=2", ["b=; Path=/", "c=3; HttpOnly"]) == "a=1; c=3"
assert douyu_needs_refresh(dy_parsed, now=1700000000 + 6 * 86400 + 10)
assert not douyu_needs_refresh(dy_parsed, now=1700000000 + 86400)


class DouyuRefreshHttp:
    def get(self, url, **kw):
        assert "safeAuth" in url and "LTP0=secret_ltp0" in kw["headers"]["Cookie"]
        return FakeResp(
            text="axiosJsonpCallback({})",
            headers={"Set-Cookie": ["dy_auth=tok2; Path=/", "acf_nickname=%E9%B1%BC%E5%8F%8B; Path=/"]},
        )


renewed_dy = douyu_refresh_session(DouyuRefreshHttp(), dy_parsed)
assert renewed_dy is not None and "dy_auth=tok2" in renewed_dy["cookie"] and renewed_dy["name"] == "鱼友"

# Bilibili guest exposes advertised high tiers as locked, while logged-in SESSDATA unlocks them (no AV1).
class BiliAuthStub:
    def __init__(self, valid_cookie=True):
        self.valid_cookie = valid_cookie
        self.seen_codecs = set()

    def get(self, url, params=None, headers=None, **kw):
        if "getRoomBaseInfo" in url:
            assert params["room_ids"] in ("6", "60006") and "Cookie" not in headers
            room = {"room_id": 60006, "short_id": 6, "uname": "测试主播", "title": "测试房"}
            return FakeResp({"data": {"by_room_ids": {"60006": room}}})
        if "get_info" in url:
            return FakeResp({"data": {"room_id": 6, "title": "测试房"}})
        if "member/web/account" in url:
            return FakeResp({"code": 0 if self.valid_cookie else -101})
        if "getRoomPlayInfo" in url:
            self.seen_codecs.add(params["codec"])
            has_cookie = "SESSDATA=" in (headers or {}).get("Cookie", "") and self.valid_cookie
            req_qn = int(params["qn"])
            ack_qn = req_qn if has_cookie and req_qn in (10000, 400, 250) else 250
            return FakeResp(
                {
                    "data": {
                        "playurl_info": {
                            "playurl": {
                                "g_qn_desc": [
                                    {"qn": 10000, "desc": "原画"},
                                    {"qn": 400, "desc": "蓝光"},
                                    {"qn": 250, "desc": "超清"},
                                ],
                                "stream": [
                                    {
                                        "format": [
                                            {
                                                "format_name": "flv",
                                                "codec": [
                                                    {
                                                        "codec_name": "avc",
                                                        "current_qn": ack_qn,
                                                        "accept_qn": [10000, 400, 250],
                                                        "base_url": f"/live_{ack_qn}.flv",
                                                        "url_info": [
                                                            {"host": "https://bili.example.invalid", "extra": "?t=1"}
                                                        ],
                                                    }
                                                ],
                                            }
                                        ]
                                    }
                                ],
                            }
                        }
                    }
                }
            )
        raise AssertionError(url)


bili_guest_stub = BiliAuthStub()
bili_guest_info = RoomInfo("bili")
with patch.object(sl_session.http, "get", side_effect=bili_guest_stub.get):
    bili_guest_groups = bili_groups(sl_session, "6", bili_guest_info, "")
assert (bili_guest_info.author, bili_guest_info.title, bili_guest_info.room_id) == ("测试主播", "测试房", "60006")
assert bili_guest_stub.seen_codecs == {"0,1"}
assert list(bili_guest_groups) == ["250"]
assert bili_guest_info.locked == ["10000", "400"]
assert bili_guest_info.options(bili_guest_info.menu_keys) == [
    ["10000", "原画"],
    ["400", "蓝光"],
    ["250", "超清"],
]

bili_login_stub = BiliAuthStub(valid_cookie=True)
bili_login_info = RoomInfo("bili")
with patch.object(sl_session.http, "get", side_effect=bili_login_stub.get):
    bili_login_groups = bili_groups(
        sl_session, "60006", bili_login_info, "10000", auth={"cookie": "SESSDATA=ok"}
    )
assert bili_login_info.author == "测试主播"
assert list(bili_login_groups) == ["10000", "400", "250"]
assert bili_login_info.locked == []

# A missing or unrelated record must never supply another room's name.
unrelated = FakeResp({"data": {"by_room_ids": {"42": {"short_id": 7, "uname": "其他主播"}}}})
fallback = {"room_id": 60006, "title": "测试房"}
with patch.object(sl_session.http, "get", side_effect=[unrelated, FakeResp({"data": fallback})]):
    assert _bili_room_metadata(sl_session, "6") == fallback

expired_notified = []
bili_exp_stub = BiliAuthStub(valid_cookie=False)
bili_exp_info = RoomInfo("bili")
with patch.object(sl_session.http, "get", side_effect=bili_exp_stub.get):
    bili_exp_groups = bili_groups(
        sl_session,
        "6",
        bili_exp_info,
        "10000",
        auth={"cookie": "SESSDATA=stale"},
        on_auth=expired_notified.append,
    )
assert list(bili_exp_groups) == ["250"]
assert bili_exp_info.locked == ["10000", "400"]
assert expired_notified == [{}]


# Douyu guest exposes non-diamondFan rate=0 as locked; logged-in session unlocks rate=0 without sending LTP0.
class DouyuAuthStub(DouyuStub):
    def __init__(self):
        super().__init__()
        self.last_cookie = ""

    def post(self, url, data=None, headers=None, **kw):
        cookie = (headers or {}).get("Cookie", "")
        self.last_cookie = cookie
        assert "LTP0" not in cookie and "acf_stk" not in cookie
        has_login = "dy_auth=tok1" in cookie and data["did"] == "1234567890abcdef"
        rate = int(data["rate"])
        cdn = data["cdn"] or "hw-h5"
        ack = rate if (has_login and rate in (0, 4, 3)) else (4 if rate in (0, 8, 4) else rate)
        multirates = [
            {"name": "原画2K60", "rate": 0, "bit": 12000, "diamondFan": 0},
            {"name": "钻粉超清", "rate": 8, "bit": 8000, "diamondFan": 1},
            {"name": "蓝光4M", "rate": 4, "bit": 4000, "diamondFan": 0},
            {"name": "超清", "rate": 3, "bit": 2000, "diamondFan": 0},
        ]
        return FakeResp(
            {
                "error": 0,
                "data": {
                    "rate": ack,
                    "rtmp_cdn": cdn,
                    "rtmp_url": f"https://{cdn}.example.invalid/live",
                    "rtmp_live": f"room_{ack}.flv?token=1",
                    "cdnsWithName": [{"cdn": "hw-h5"}],
                    "multirates": multirates,
                },
            }
        )


dy_guest_auth_stub = DouyuAuthStub()
dy_guest_info = RoomInfo("douyu")
with (
    patch.object(sl_session.http, "get", side_effect=dy_guest_auth_stub.get),
    patch.object(sl_session.http, "post", side_effect=dy_guest_auth_stub.post),
    patch.object(sl_session.http, "mount"),
):
    dy_guest_map = douyu_groups(sl_session, "6979222", dy_guest_info, "")
assert list(dy_guest_map) == ["4", "3"]
assert dy_guest_info.locked == ["0"]  # rate=8 (diamondFan=1) must not be marked login-unlockable
assert dy_guest_info.menu_keys == ["0", "4", "3"]

dy_logged_stub = DouyuAuthStub()
dy_logged_info = RoomInfo("douyu")
with (
    patch.object(sl_session.http, "get", side_effect=dy_logged_stub.get),
    patch.object(sl_session.http, "post", side_effect=dy_logged_stub.post),
    patch.object(sl_session.http, "mount"),
):
    dy_logged_map = douyu_groups(
        sl_session,
        "6979222",
        dy_logged_info,
        "0",
        auth={
            "cookie": "dy_auth=tok1; dy_did=1234567890abcdef",
            "did": "1234567890abcdef",
            "ltp0": "secret_ltp0",
            "saved_at": int(time.time()),
        },
    )
assert list(dy_logged_map) == ["0", "4", "3"]
assert dy_logged_info.locked == []
print("Bilibili and Douyu QR auth helpers, locked tiers, and logged-in unlock checks passed")

import io
import tempfile
import live_status
import media_io
import timeshift
from chat_live import _bili_discover_credentials

# Bilibili chat reuses logged-in SESSDATA + DedeUserID to unmask usernames.
class BiliChatAuthStub:
    def __init__(self):
        self.dm_cookie = ""

    def get(self, url, params=None, headers=None, **kw):
        if "web-interface/nav" in url:
            return FakeResp(
                {
                    "code": 0,
                    "data": {
                        "mid": 987654,
                        "wbi_img": {
                            "img_url": "https://i0.hdslb.com/bfs/wbi/" + "a" * 32 + ".png",
                            "sub_url": "https://i0.hdslb.com/bfs/wbi/" + "b" * 32 + ".png",
                        },
                    },
                }
            )
        if "getDanmuInfo" in url:
            self.dm_cookie = (headers or {}).get("Cookie", "")
            return FakeResp(
                {
                    "code": 0,
                    "data": {
                        "token": "auth_tok_1",
                        "host_list": [{"host": "tx-gz-live-comet.chat.bilibili.com", "wss_port": 443}],
                    },
                }
            )
        raise AssertionError(url)


bili_chat_stub = BiliChatAuthStub()
bili_chat_hints = {
    "bili_rid": "6",
    "bili_cookie": "SESSDATA=valid_sess; DedeUserID=987654; buvid3=B3TEST",
}
with patch("chat_live.metadata_session") as mock_ms:
    mock_ms.return_value.__enter__.return_value = Stub({})
    mock_ms.return_value.__enter__.return_value.http = bili_chat_stub
    r_rid, r_uid, r_tok, r_b3, r_cookie, r_eps = _bili_discover_credentials(
        "6", bili_chat_hints, force_refresh=True, use_auth=True
    )
assert r_rid == 6 and r_uid == 987654 and r_tok == "auth_tok_1" and r_b3 == "B3TEST"
assert "SESSDATA=valid_sess" in bili_chat_stub.dm_cookie and "buvid3=B3TEST" in r_cookie

# Bridge error classification + automatic FLV stream reconnection into existing DVR cache.
assert bridge._classify_exception(None) == ""
assert bridge._classify_exception(TimeoutError("read timed out")) == "network"
assert bridge._classify_exception(ValueError("HTTP 403 Forbidden")) == "restricted"
assert bridge._classify_exception(bridge.RoomError("offline")) == "offline"
assert douyin_status is quality.douyin_status and huya_status is quality.huya_status
assert douyin_decode_pushframe(b"\x08\x80\x80") == ([], None)
from extra_live import media as extra_media

assert isinstance(extra_media(sl_session, "https://cdn.example.invalid/live/TEST.M3U8", {}), HLSStream)


async def check_heartbeat_failure():
    ws = Mock(closed=False, receive=asyncio.Event().wait, close=AsyncMock())
    ws.send_bytes = AsyncMock(side_effect=ConnectionError("heartbeat failed"))
    try:
        async with asyncio.timeout(1):
            await _serve_binary_ws(
                ws, heartbeat_bytes=b"ping", heartbeat_interval=0, recv_timeout=60,
                on_binary=AsyncMock(), emit=Mock(), is_active=lambda: True, label="test",
            )
    except ConnectionError as error:
        assert str(error) == "heartbeat failed"
    else:
        raise AssertionError("heartbeat failure did not reach the reconnect loop")
    ws.close.assert_awaited_once()


asyncio.run(check_heartbeat_failure())


def _sample_flv_tag(t, key=False, conf=False):
    b = bytes([0x17 if key else 0x27, 0 if conf else 1]) + b"x" * 40
    return timeshift.stamp(
        bytes([9]) + len(b).to_bytes(3, "big") + bytes(7) + b + (len(b) + 11).to_bytes(4, "big"), t
    )


_flv_seg = timeshift.HEADER + _sample_flv_tag(0, True, True) + _sample_flv_tag(500, True)
reconn_calls = []
reconn_events = []


def fake_reconn_resolve(site, rid, url, legacy, wanted, strict, listing, **kwargs):
    reconn_calls.append((wanted, strict))
    if len(reconn_calls) <= 2:
        stream = Mock()
        stream.open.return_value = io.BytesIO(_flv_seg)
        return "source", [["source", "原画"]], kwargs["attempt"].probe(stream)
    raise bridge.RoomError("offline", "room offline")


with tempfile.TemporaryDirectory() as tmpdir:
    old_send = bridge.send
    old_resolve = bridge.resolve
    old_backoffs = bridge.Room.RECONNECT_BACKOFFS
    bridge.shutdown.clear()
    try:
        bridge.send = lambda kind, **fields: reconn_events.append((kind, fields))
        bridge.resolve = fake_reconn_resolve
        bridge.Room.RECONNECT_BACKOFFS = (0.01, 0.01)
        rm = bridge.Room("hy", "123", BASE["hy"] + "123", "", tmpdir)
        rm.open(1, "start", "")
        assert len(reconn_calls) == 3, reconn_calls
        assert rm.dvr_source == 2 and rm.dvr.finished
        statuses = [f.get("text", "") for k, f in reconn_events if k == "status"]
        assert any("直播连接已自动恢复" in s for s in statuses), statuses
        assert any("主播已下播" in s for s in statuses), statuses
    finally:
        bridge.shutdown.set()
        rm.player.thread.join(timeout=2)
        rm.dvr.file.close()
        bridge.shutdown.clear()
        bridge.send = old_send
        bridge.resolve = old_resolve
        bridge.Room.RECONNECT_BACKOFFS = old_backoffs

# One successful reconnect, then a failed first write must preserve the last playable source.
streams = [io.BytesIO() for _ in range(3)]
head = _sample_flv_tag(0, True)
candidates = [
    (str(i), [[str(i), "原画"]], (stream, iter(()), head, timeshift.HEADER))
    for i, stream in enumerate(streams)
]
with (
    patch.object(bridge, "Player"),
    patch.object(bridge, "send"),
    patch.object(bridge, "close_async", side_effect=lambda stream: stream.close()) as close_stream,
    patch.object(bridge.Room, "RECONNECT_BACKOFFS", (0, 0)),
    patch.object(bridge.Room, "_resolve_once", side_effect=candidates),
    patch.object(media_io, "write_at", side_effect=[len(head), len(head), OSError("cache full")]),
):
    rm = bridge.Room("hy", "123", BASE["hy"] + "123", "", "")
    with rm.dvr.file:
        rm.open(1, "start", "")
        assert close_stream.call_count == len(streams) and all(stream.closed for stream in streams)
        assert rm.quality == "1" and rm.dvr.source == rm.dvr_source == 2
        assert rm.dvr.finished and rm.dvr.key(-1).pos < rm.dvr.end and rm.dvr.latest == 40

# A short second write after wrapping invalidates only the overwritten keyframe.
ring = timeshift.Cache(limit=2 * len(head) + 4)
with ring.file:
    ring.append(head, timeshift.HEADER, 1)
    second = _sample_flv_tag(500, True)
    ring.append(second, timeshift.HEADER, 1)
    ring.finished = True
    write = media_io.write_at

    def short_wrap(storage, data, offset):
        return write(storage, data if offset else data[:1], offset)

    with patch.object(media_io, "write_at", short_wrap):
        try:
            ring.append(head, timeshift.HEADER, 2)
        except OSError:
            pass
        else:
            raise AssertionError("short write accepted")
    assert ring.finished and ring.source == 1 and ring.latest == ring.raw == 500
    assert len(ring.keys) == 1 and ring.key(-1).pos == len(head) and ring.end == 2 * len(head)
    assert ring.read(ring.key(-1).pos, len(second)) == second
print("Bilibili auth chat, heartbeat, error classification, FLV reconnect and write failure checks passed")


def check_status_rows():
    """The macOS reader expects pairs. Windows explicitly requests a third field."""
    live, missing = BASE["hy"] + "123", BASE["hy"] + "456"

    def lookup(address, with_author):
        if address == missing:
            raise TimeoutError
        return ("live", "测试主播") if with_author else "live"

    for args, author, fallback in [([], [], []), (["--with-author"], ["测试主播"], [""])]:
        with (
            patch.object(live_status, "check", side_effect=lookup),
            patch.object(sys, "argv", ["live_status.py", *args]),
            patch.object(sys, "stdin", io.StringIO(json.dumps([live, missing, live]))),
            patch.object(sys, "stdout", io.StringIO()) as output,
        ):
            live_status.main()
        rows = [json.loads(line) for line in output.getvalue().splitlines()]
        assert sorted(rows) == sorted([[live, "live", *author], [missing, "unknown", *fallback]])
    print("Status rows: legacy pairs, optional author, deduplication and failure fallback passed.")


def check_shared_media():
    """Feed the Windows media fixtures through both ingestion paths without a live room."""
    samples = Path(__file__).resolve().parents[2] / "windows/Tests/Fixtures/media"
    flv = (samples / "sample-h264-aac.flv").read_bytes()
    ts = (samples / "sample-h264-aac.ts").read_bytes()

    def ingest(grouped):
        stream = Mock()
        stream.open.return_value = io.BytesIO(flv)
        cache = timeshift.Cache()
        with cache.file, stream.open.return_value:
            _, tags, head, init = bridge.first_key(stream, grouped=grouped)
            assert tags is not None and init.startswith(timeshift.HEADER)
            cache.append(head, init, 1)
            for item in tags:
                if grouped:
                    cache.append_batch(item, 1)
                else:
                    cache.append(*item, 1)
            assert len(cache.keys) >= 5 and cache.latest >= 5000
            return list(cache.keys), cache.latest, cache.read(0, cache.end)

    assert ingest(grouped=False) == ingest(grouped=True), "FLV keyframes, timeline or bytes diverged"
    for grouped in (False, True):
        stream = Mock()
        stream.open.return_value = io.BytesIO(ts)
        with stream.open.return_value:
            fd, tags, first, init = bridge.first_key(stream, grouped=grouped)
            assert tags is None and init is None and first + fd.read() == ts
    print("Shared fixtures: FLV keyframes, timeline and bytes match. TS passthrough is intact.")


def check_early_menu(site, supersede=False):
    """Hold the second lookup until the room has already handed a validated FLV to Player."""
    waiting, release, drained = threading.Event(), threading.Event(), threading.Event()
    bili, douyu = BiliAuthStub(valid_cookie=False), DouyuAuthStub()
    stalled = []

    def stall():
        waiting.set()
        if not release.wait(5):
            stalled.append("playback waited for optional metadata")

    def get(url, **kwargs):
        if site == "douyu":
            return douyu.get(url, **kwargs)
        if supersede:
            if "member/web/account" in url:
                stall()
        elif kwargs.get("params", {}).get("qn") == 400:
            stall()
        return bili.get(url, **kwargs)

    def post(url, data, **kwargs):
        if data["rate"] == "8":
            stall()
        return douyu.post(url, data, **kwargs)

    rid, selected, final, locked = (
        ("6", "250", ["10000", "400", "250"], ["10000", "400"])
        if site == "bili" else ("6979222", "4", ["0", "4", "3"], ["0"])
    )
    auth = {"cookie": "SESSDATA=stale"} if supersede else None
    with (
        patch("streamlink.Streamlink", return_value=sl_session),
        patch.object(sl_session.http, "get", side_effect=get),
        patch.object(sl_session.http, "post", side_effect=post),
        patch.object(sl_session.http, "mount"),
        patch.object(HTTPStream, "open", return_value=io.BytesIO(_flv_seg)) as opened,
        patch.object(bridge, "Player"),
        patch.object(bridge, "send") as sent,
    ):
        room = bridge.Room(site, rid, BASE[site] + rid, "", "", auth=auth)
        room.auto_reconnect = False
        room.serial, room.busy = 1, True
        with room.dvr.file:
            try:
                room.open(1, "start", "")
                assert waiting.wait(2) and not stalled
                room.player.seek.assert_called_once_with(-1)
                assert room.dvr.keys and room.quality == selected and not room.busy
                assert [k for k, _ in room.menu] == [selected] and not room.menu_complete
                if supersede:
                    with room.guard:
                        room._attempt()
                        room.auth = {"cookie": "SESSDATA=new"}
                room.routes.schedule_menu(drained.set)
            finally:
                release.set()
            assert drained.wait(2) and not stalled
            opened.assert_called_once()
            events = [c.kwargs for c in sent.call_args_list if c.args == ("quality",)]
            assert all(e["selected"] == selected and e["busy"] == "0" for e in events)
            assert [k for k, _ in json.loads(events[0]["options"])] == [selected]
            if supersede:
                assert room.auth == {"cookie": "SESSDATA=new"} and len(events) == 1
                assert not any(c.args == ("auth",) for c in sent.call_args_list)
            else:
                assert room.menu_complete and len(events) == 2
                assert [k for k, _ in json.loads(events[1]["options"])] == final
                assert json.loads(events[1]["locked"]) == locked


def check_room_routes():
    payload = _flv_seg + _sample_flv_tag(600)
    with (
        patch.object(bridge, "douyin_room", return_value=dy_reflow_room),
        patch.object(bridge, "Player"),
        patch.object(bridge, "send"),
        patch.object(HTTPStream, "open", autospec=True) as opened,
    ):
        room = bridge.Room("dy", "", "", "7300000000000000001", "")
        room.RECONNECT_BACKOFFS = (0,)
        room.serial, room.busy = 1, True
        with room.dvr.file, patch.object(room.dvr, "append_batch", wraps=room.dvr.append_batch) as batch:
            opened.side_effect = [io.BytesIO(payload), io.BytesIO(payload)]
            room.open(1, "quality", "hd")
            # Prefer the equivalent lower bitrate, then avoid that host after the interruption.
            expected = [s.url for s in reversed(dy_streams["hd"])]
            assert [c.args[0].url for c in opened.call_args_list] == expected
            assert room.quality == "hd" and room.dvr_source == 2 and room.dvr.latest == 240
            assert batch.call_count == 2
            before = room.menu, room.dvr.end, room.dvr.latest
            opened.reset_mock()
            opened.side_effect = [io.BytesIO(timeshift.HEADER + _sample_flv_tag(0))]
            room.serial, room.busy = 2, True
            room.open(2, "quality", "origin")
            opened.assert_called_once()
            assert room.active == 1 and room.quality == "hd" and not room.busy
            assert before == (room.menu, room.dvr.end, room.dvr.latest)


def check_delayed_backup(packet):
    """A valid FLV header without a keyframe cannot beat a playable direct stream."""
    entered, closed = threading.Event(), threading.Event()
    slow, fast, spare = [Mock(url=f"https://{i}.invalid/live") for i in range(3)]
    blocked = slow.open.return_value

    def read(size):
        if not entered.is_set():
            entered.set()
            return timeshift.HEADER
        closed.wait(4)
        return b""

    blocked.read.side_effect = read
    blocked.close.side_effect = closed.set
    fast.open.side_effect = lambda: entered.wait(2) and io.BytesIO(packet)

    def receive(fd, first, ended=None):
        assert first == packet and ended is not None
        fd.close()
        ended.set()

    menus = RoomInfo("dy"), {"hd": [slow, fast, spare]}, {}
    with (
        patch.object(quality, "menu", return_value=menus),
        patch.object(stream_routes.Attempt, "HEDGE", 0.01),
        patch.object(bridge, "Player"),
        patch.object(bridge, "send") as sent,
    ):
        room = bridge.Room("dy", "1", BASE["dy"] + "1", "", "")
        room.auto_reconnect = False
        room.player.passthrough.side_effect = receive
        with room.dvr.file:
            room.open(1, "start", "")
            assert room.raw and room.routes.last_host == "1.invalid" and closed.wait(2)
            assert any(c.args == ("raw",) for c in sent.call_args_list)
            room.player.passthrough.assert_called_once()
            blocked.close.assert_called_once()
            spare.open.assert_not_called()


def check_flv_blocks():
    tags = [_sample_flv_tag(40 * i, i % 25 == 0) for i in range(100)]
    stream = Mock()
    stream.open.return_value = io.BytesIO(timeshift.HEADER + b"".join(tags))
    with patch.object(bridge, "Player"):
        room = bridge.Room("hy", "1", "test", "", "")
        fd, batches, head, init = room._attempt().probe(stream)
        cache = room.dvr
        with (
            cache.file, fd,
            patch.object(media_io, "write_at", wraps=media_io.write_at) as writes,
            patch.object(media_io, "read_at", wraps=media_io.read_at) as reads,
        ):
            room.active = 1
            room._accept_source("hd", [], [], batches, head, init, fd)
            assert writes.call_count == 1 and cache.key(-1).ms == 0
            assert room._consume(1, batches)
            end, ms, data, switch = cache.batch(0, 1, 0)
            assert (writes.call_count, reads.call_count) == (2, 1)
            assert data == b"".join(tags) and end == cache.end and ms == 3960 and not switch
            assert [key.ms for key in cache.keys] == [0, 1000, 2000, 3000]
            cache.append(head, init, 2)
            assert cache.batch(end, 1, 0)[-1].source == 2
            assert timeshift.timestamp(cache.batch(end, 2, 4000)[2]) == 0

    cache = timeshift.Cache(limit=10 * len(head) + 3)
    with cache.file:
        cache.append(head, init, 1)
        cache.append_batch([(tag, None) for tag in tags[1:9]], 1)
        cache.append_batch([(tags[9], init), (tags[10], None)], 1)
        key = cache.key(0)
        pos, ms, data, _ = cache.batch(key.pos, 1, key.ms)
        assert key.ms == 360 and ms == 400 and pos == cache.end
        assert data == timeshift.stamp(tags[9], 0) + timeshift.stamp(tags[10], 40)
        with patch.object(media_io, "read_at", return_value=b"") as short:
            try:
                cache.batch(key.pos, 1, key.ms)
            except OSError:
                short.assert_called_once()
            else:
                raise AssertionError("short read treated as a ring wrap")
    print("FLV first keyframe, 100 tags in 2 writes/1 read, wrap, short read and source boundary passed.")


def check_stream_recovery():
    chat = bridge.chat_version
    head = _sample_flv_tag(0, True)
    with (
        patch.object(bridge, "Player", side_effect=lambda *args: Mock()),
        patch.object(bridge, "send") as sent,
    ):
        room = bridge.Room("hy", "1", "test", "", "")
        room.serial = 1
        first = (io.BytesIO(), iter([[(_sample_flv_tag(40), None)]]), head, timeshift.HEADER)
        with (
            room.dvr.file,
            patch.object(room, "_resolve_once", return_value=("hd", [], first)) as lookup,
            patch.object(media_io, "write_at", side_effect=[len(head), OSError("disk full")]),
        ):
            room.open(1, "quality", "hd")
            lookup.assert_called_once()
            assert room.dvr.finished and room.dvr.end == len(head)
            assert "缓存写入失败" in sent.call_args.kwargs["text"]

        room = bridge.Room("hy", "1", "test", "", "")
        room.serial = 1
        raw = [("hd", [], (io.BytesIO(), None, b"ts", None)) for _ in range(4)]

        def handoff(fd, first, ended):
            fd.close()
            ended.set()

        room.player.passthrough.side_effect = handoff
        with (
            room.dvr.file,
            patch.object(room, "_resolve_once", side_effect=raw) as lookup,
            patch.object(room, "_sleep_reconnect", return_value=True) as sleep,
        ):
            room.open(1, "quality", "hd")
            assert [c.args[0] for c in sleep.call_args_list] == [1.5, 3.0, 6.0]
            assert lookup.call_count == 4 and all(c.args[:2] == ("hd", True) for c in lookup.call_args_list)
            assert all(r[2][0].closed for r in raw) and not room.current_stream
            assert "自动重连失败" in sent.call_args.kwargs["text"]

        room = bridge.Room("hy", "1", "test", "", "")
        room.quality, room.active = "hd", 1
        room.current_stream = active = io.BytesIO()
        room.last_progress = time.monotonic() - 19
        pipe = "a" * 24
        room.player.matches_pipe.side_effect = lambda name: name == pipe
        with room.dvr.file, patch.object(bridge, "close_async", side_effect=lambda fd: fd.close()) as close:
            with patch.object(room, "request") as request:
                room.command(dict(op="refresh", value="media:" + "b" * 24))
                request.assert_not_called()
                room.command(dict(op="refresh", value="media:" + pipe))
                request.assert_called_once_with("recover", "hd")
            # Simulate a user seek overtaking the decoder's recovery.
            pipe = "c" * 24
            room.serial, room.busy = 2, True
            stale = (io.BytesIO(), iter(()), head, timeshift.HEADER)
            with patch.object(room, "_resolve_once", return_value=("hd", [], stale)):
                room.open(2, "recover", "hd")
                assert stale[0].closed and not active.closed and room.active == 1 and not room.busy
                room.player.seek.assert_not_called()
            room.raw = True
            room.check_stream_progress()
            assert not active.closed
            room.raw = False
            close.reset_mock()
            room.check_stream_progress()
            room.check_stream_progress()
            close.assert_called_once_with(active)
            assert active.closed and room.current_stream is None
    assert bridge.chat_version == chat
    print("Disk failure, strict bounded direct retries, stale pipes, watchdog and chat isolation passed.")


check_status_rows()
check_shared_media()
check_flv_blocks()
check_stream_recovery()
check_early_menu("bili")
check_early_menu("douyu")
check_early_menu("bili", supersede=True)
check_room_routes()
check_delayed_backup((b"G" + bytes(187)) * 2)
check_delayed_backup(bytes(4) + b"ftypisom")
print("Shared playback: early FLV, menus, stale auth, failover, bitrate, failed switch and TS/MP4 passed.")
