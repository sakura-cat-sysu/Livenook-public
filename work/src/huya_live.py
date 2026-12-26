"""Use Huya's public room chat with Real-URL's Tars codecs."""

import re

import aiohttp
from extra_live import BROWSER_UA
from realurl.huya import Huya as Legacy
from realurl.tars import tarscore as T


def envelope(number, data=b""):
    out = T.TarsOutputStream()
    out.write(T.int32, 0, number)
    out.write(T.bytes, 1, data)
    return out.getBuffer()


class Message(T.struct):
    __tars_class__ = "RoomMessage"

    @staticmethod
    def readFrom(reader):
        return reader.read(T.int64, 0, True), reader.read(T.bytes, 1, True)


class User(T.struct):
    @staticmethod
    def readFrom(reader):
        return reader.read(T.string, 2, False, b"").decode("utf-8", "replace")


class Huya:
    heartbeat = envelope(20)
    heartbeatInterval = 30

    @staticmethod
    async def get_ws_info(url):
        headers = {"User-Agent": BROWSER_UA}
        async with aiohttp.ClientSession(headers=headers) as client, client.get(url) as resp:
            body = await resp.text()
        presenter = re.search(r'"lPresenterUid"\s*:\s*"?(\d+)', body)
        if not presenter:
            presenter = re.search(r'"uid"\s*:\s*"?(\d+)', body)
        if not presenter:
            raise ValueError("No public broadcaster id")
        uid = presenter[1]
        channels = T.vctclass(T.string)
        data = T.TarsOutputStream()
        data.write(channels, 0, channels(["live:" + uid, "chat:" + uid]))
        data.write(T.string, 1, "")
        return "wss://wsapi.huya.com/", [envelope(16, data.getBuffer()), Huya.heartbeat]

    @staticmethod
    def decode_msg(content):
        r = T.TarsInputStream(content)
        cmd = r.read(T.int32, 0, False)
        if cmd == 7:
            return Legacy.decode_msg(content)
        if cmd != 22:
            return []
        push = T.TarsInputStream(r.read(T.bytes, 1, True))
        push.read(T.string, 0, False)
        entries = push.read(T.vctclass(Message), 1, True)
        messages = []
        for kind, data in entries:
            if kind != 1400:
                continue
            msg = T.TarsInputStream(data)
            author = msg.read(User, 0, False, "观众")
            text = msg.read(T.string, 3, True).decode("utf-8", "replace")
            messages.append(dict(name=author, content=text, msg_type="danmaku"))
        return messages
