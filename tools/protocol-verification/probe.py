"""Inspect F_PLAYER_STATS payloads and compare them with WarTestProbe events."""
import argparse
import codecs
import os
from pathlib import Path
import re
import struct
import sys
import time


FIELDS = ("dpsHundredths", "armor", "battleLevel", "battleLevelWithRenown")
EVENTS = {"hp": ("hp", "maxHp"), "ap": ("ap", "maxAp"),
          "morale": ("percent", "level"), "combat": ("inCombat",),
          "target": ("classification", "id", "type")}
MARKER = re.compile(r"WTP1\|(ready|stats\|[0-9]+(?:\|(?:[0-9]+|\?)){4}|"
                    r"(?:hp|ap|combat|target|morale)\|[0-9]+(?:\|(?:-?[0-9]+|\?)){3})\|END")


def header(hex_text):
    data = bytes.fromhex(hex_text)
    if len(data) != 72 or data[0] != 21:
        raise ValueError("expected the V2 72-byte, 21-entry F_PLAYER_STATS payload without framing")
    return struct.unpack_from(">HHBB", data, 2)


def records(chunks):
    """Incremental decoding: the file or an individual UTF-16 code unit can be split."""
    decoder = codecs.getincrementaldecoder("utf-16-le")()
    pending = ""
    for chunk in chunks:
        pending += decoder.decode(chunk)
        end = 0
        for match in MARKER.finditer(pending):
            yield match[1]
            end = match.end()
        pending = pending[end:][-256:]


def observe(record):
    _, seq, *values = record.split("|")
    return int(seq), tuple(None if value == "?" else int(value) for value in values)


def describe(values, expected=None):
    parts = []
    for index, (name, value) in enumerate(zip(FIELDS, values)):
        text = f"{name}={value if value is not None else 'unavailable'}"
        if expected is not None and expected[index] != value:
            text += f" (expected {expected[index]})"
        parts.append(text)
    return "  ".join(parts)


def describe_event(record):
    if record == "ready":
        return "WarTestProbe ready"
    kind = record.split("|")[0]
    seq, values = observe(record)
    fields = describe(values) if kind == "stats" else "  ".join(
        f"{key}={value if value is not None else '?'}" for key, value in zip(EVENTS[kind], values))
    return f"{kind} #{seq}  {fields}"


def chunks(path, watch, timeout):
    # Live checks must never accept an event left over from an earlier run.
    initial = path.stat() if watch and path.exists() else None
    offset = initial.st_size if initial else 0
    if offset % 2:
        offset -= 1  # the writer may be partway through a UTF-16 code unit
    deadline = time.monotonic() + timeout
    identity = (initial.st_dev, initial.st_ino) if initial else None
    if watch:
        print(f"Watching {path} from byte {offset}", flush=True)
    while True:
        try:
            with path.open("rb") as file:
                stat = os.fstat(file.fileno())
                replaced = identity is not None and identity != (stat.st_dev, stat.st_ino)
                if replaced or stat.st_size < offset:
                    raise ValueError("log replaced or truncated; restart observation")
                identity = stat.st_dev, stat.st_ino
                if stat.st_size >= 2 and file.read(2) != codecs.BOM_UTF16_LE:
                    raise ValueError("expected a UTF-16LE log with BOM")
                file.seek(offset)
                while offset < stat.st_size:
                    block = file.read(min(8192, stat.st_size - offset))
                    if not block:
                        raise ValueError("log truncated while reading")
                    offset += len(block)
                    yield block
        except FileNotFoundError:
            if not watch or identity is not None:
                raise
        if not watch or time.monotonic() >= deadline:
            return
        time.sleep(0.1)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", nargs="?", type=Path, help="logs/WarTestProbe.log")
    parser.add_argument("--payload", help="hex V2 payload, without opcode or frame")
    parser.add_argument("--watch", action="store_true", help="only read new events, starting now")
    parser.add_argument("--timeout", type=float, default=60, help="watch duration in seconds")
    args = parser.parse_args(argv)
    if not args.log and (args.watch or not args.payload):
        parser.error("supply a log file or --payload")
    if not 0 < args.timeout <= 3600:
        parser.error("timeout must be in (0, 3600]")
    try:
        expected = header(args.payload) if args.payload is not None else None
        if expected:
            print("0x46  " + describe(expected))
        if not args.log:
            return 0
        seen = False
        previous = {}
        for record in records(chunks(args.log, args.watch, args.timeout)):
            if record == "ready":
                print("WarTestProbe ready", flush=True)
                previous.clear()
                continue
            seq, values = observe(record)
            kind = record.split("|")[0]
            stream = "stats" if kind == "stats" else "events"
            if stream in previous and seq != previous[stream] + 1:
                print(f"{stream} sequence discontinuity: {previous[stream]} → {seq}", file=sys.stderr)
            previous[stream] = seq
            if kind != "stats":
                print(describe_event(record), flush=True)
                if not expected:
                    seen = True
                continue
            print(f"stats #{seq}  " + describe(values, expected), flush=True)
            seen = True
            if expected and values == expected:
                print("Values match; packet delivery and event correlation are unverified.")
                return 0
        if not seen:
            print("No complete stats events observed.", file=sys.stderr)
            return 2
        return 1 if expected else 0
    except (ValueError, OSError) as error:
        print(error, file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
