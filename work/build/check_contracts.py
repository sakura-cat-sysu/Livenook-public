"""Check the documented platform and IPC tables without an app bundle or network."""

import ast
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SRC = ROOT / "work/src"
FIXTURES = ROOT / "windows/Tests/Fixtures"
DOC = (ROOT / "docs/架构与协议.md").read_text(encoding="utf-8")
sys.path.insert(0, str(SRC))
from room_links import BASE


def table(first_column):
    """Read the simple pipe tables in the protocol reference."""
    header = re.search(rf"^\|\s*{re.escape(first_column)}\s*\|.*$", DOC, re.MULTILINE)
    if not header:
        raise ValueError(f"Missing protocol table: {first_column}")
    for line in DOC[header.end() :].splitlines()[2:]:
        if not line.startswith("|"):
            break
        yield [cell.strip() for cell in line.strip().strip("|").split("|")]


def compare(label, expected, actual):
    if expected != actual:
        raise SystemExit(f"{label} mismatch\nexpected: {expected}\nactual:   {actual}")


def check_platforms():
    swift = (SRC / "Favorites.swift").read_text(encoding="utf-8")
    platforms = re.findall(
        r'\(\s*name:\s*"([^"]+)",\s*code:\s*"([^"]+)",\s*base:\s*"([^"]+)"\s*\)', swift
    )
    if not platforms:
        raise ValueError("Cannot read RoomLink.platforms")
    rows = [[str(i), name, f"`{code}`", f"`{base}`"] for i, (name, code, base) in enumerate(platforms)]
    compare("RoomLink.platforms / docs", rows, [row[:4] for row in table("下标")])
    compare("RoomLink.platforms / BASE", {code: base for _, code, base in platforms}, BASE)
    compare("Unique platform codes", len(platforms), len(BASE))
    links = json.loads((FIXTURES / "room-links.json").read_text(encoding="utf-8"))
    compare(
        "RoomLink.platforms / Windows fixtures",
        [(i, *platform) for i, platform in enumerate(platforms)],
        [(p["index"], p["name"], p["code"], p["baseUrl"]) for p in links["platforms"]],
    )


def check_fixtures(commands, events):
    """Exercise the same wire examples as the Windows protocol tests."""
    samples = json.loads((FIXTURES / "protocol-commands.json").read_text(encoding="utf-8"))["commands"]
    compare("Swift commands / Windows fixtures", commands, sorted({c["op"] for c in samples}))
    for sample in samples:
        if not isinstance(sample["value"], str):
            raise ValueError(f"Expected a string value for {sample['op']}")

    lines = (FIXTURES / "protocol-events.jsonl").read_text(encoding="utf-8").splitlines()
    messages = [json.loads(line) for line in lines]
    compare("Python events / Windows fixtures", sorted(events), sorted(m["kind"] for m in messages))
    for message in messages:
        kind = message["kind"]
        compare(f"{kind} fixture fields", sorted(events[kind]), sorted(message.keys() - {"kind"}))
        if not all(isinstance(value, str) for value in message.values()):
            raise ValueError(f"Expected string fields for {kind}")
        for field in ("options", "locked"):
            if field in message and not isinstance(json.loads(message[field]), list):
                raise ValueError(f"Expected an encoded array for {kind}.{field}")


def event_fields():
    """Collect keyword fields across branches, including optional ones like unavailable."""
    events = {}
    for name in ("bridge.py", "timeshift.py"):
        tree = ast.parse((SRC / name).read_text(encoding="utf-8"), filename=name)
        for call in ast.walk(tree):
            if not isinstance(call, ast.Call) or ast.unparse(call.func) not in ("send", "self.send"):
                continue
            kind = ast.literal_eval(call.args[0])
            events.setdefault(kind, set()).update(field.arg for field in call.keywords)
    return events


def check_messages():
    # The current dispatchers use literal command names and string-valued Swift cases.
    sources = [SRC / "main.swift", *sorted(SRC.glob("[A-Z]*.swift"))]
    swift = "\n".join(path.read_text(encoding="utf-8") for path in sources)
    python = (SRC / "bridge.py").read_text(encoding="utf-8")
    commands = sorted(set(re.findall(r'\bcommand\(\s*"(\w+)"', swift)))
    handled = re.findall(r'(?:\bop|\.get\("op"\))\s*(?:==|!=)\s*"(\w+)"', python)
    compare("Swift commands / bridge.py", commands, sorted(set(handled)))
    compare("Swift commands / docs", commands, sorted(row[0].strip("`") for row in table("`op`")))

    session = (SRC / "RoomSession.swift").read_text(encoding="utf-8")
    received = re.findall(r'\bcase\s+"(\w+)"\s*:', session)
    events = event_fields()
    compare("Python events / RoomSession", sorted(events), sorted(received))
    rows = list(table("`kind`"))
    compare("Python events / docs", sorted(events), sorted(row[0].strip("`") for row in rows))
    for kind, fields, _ in rows:
        expected = events[kind.strip("`")]
        compare(f"{kind} fields / docs", sorted(expected), sorted(re.findall(r"`(\w+)`", fields)))
    check_fixtures(commands, events)
    print(f"Docs and fixtures match {len(BASE)} platforms, {len(commands)} commands and {len(events)} events.")


if __name__ == "__main__":
    check_platforms()
    check_messages()
