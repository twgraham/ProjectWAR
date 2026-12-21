"""Inspect a development capture or coordinate fixed, reversible display trials."""
import argparse
import json
from pathlib import Path
import struct
import sys
import time
from uuid import UUID

from probe import describe, describe_event, header, observe, records


def decode(row):
    data = bytes.fromhex(row["Hex"])
    opcode = row["Opcode"]
    if opcode == 0x88:
        return f"S_PLAYER_INITTED (OID only) oid={struct.unpack('>H', data)[0]}"
    if opcode == 0x46:
        return "F_PLAYER_STATS " + describe(header(row["Hex"]))
    if opcode == 0x05:
        hp, maximum, ap, cap, morale, limit = struct.unpack(">IIHHHH", data)
        return f"F_PLAYER_HEALTH hp={hp}/{maximum} ap={ap}/{cap} morale={morale}/{limit}"
    if opcode == 0x14:
        caster, target, hp, pct = struct.unpack_from(">HHIB", data)
        return f"F_HIT_PLAYER caster={caster} target={target} hp={hp} percent={pct}"
    if opcode == 0x5E:
        target, actor, flags = struct.unpack_from(">HHB", data)
        return f"F_SET_TARGET actor={actor} target={target} flags=0x{flags:02X}"
    if opcode == 0xE4 and data[2] == 26:
        return f"F_UPDATE_STATE oid={int.from_bytes(data[:2], 'big')} combat={data[3]}"
    raise ValueError("unexpected opcode or state")


class Tail:
    """Keep a separate byte cursor per file. Never parse a partial line."""
    def __init__(self, path, client=False):
        self.path = path
        self.client = client
        stat = path.stat()
        self.identity = stat.st_dev, stat.st_ino
        self.offset = 0
        if client:
            with path.open("rb") as source:
                if source.read(2) != b"\xff\xfe":
                    raise ValueError("expected UTF-16LE probe log")
            self.offset = stat.st_size

    def read(self):
        stat = self.path.stat()
        if self.identity != (stat.st_dev, stat.st_ino) or stat.st_size < self.offset:
            raise ValueError(f"{self.path} replaced or truncated")
        with self.path.open("rb") as source:
            source.seek(self.offset)
            data = source.read()
        end = data.rfind(b"\n\x00" if self.client else b"\n")
        if end < 0:
            return []
        length = end + (2 if self.client else 1)
        self.offset += length
        if self.client:
            return list(records([data[:length]]))
        return [json.loads(line) for line in data[:length].splitlines()]


def stats_steps(original, field):
    header(original.hex())
    changed = bytearray(original)
    prefix = "" if field == "armor" else field + "-"
    if field == "armor":
        changed[5] ^= 1
    elif field == "dps":
        changed[3] ^= 0x40
    else:
        offset = {"battle": 6, "renown": 7}[field]
        if not 1 <= changed[offset] <= 40:
            raise ValueError(f"{field} requires a displayed level between 1 and 40")
        changed[offset] += -1 if changed[offset] == 40 else 1
    return [(prefix + stage, 0x46, data, header(data.hex()))
            for stage, data in (("baseline", original), ("change", changed), ("restore", original))]


def health_steps(original, oid):
    hp, maximum, *_ = struct.unpack(">IIHHHH", original)
    if not oid or not 0 < hp <= maximum <= 65535:
        raise ValueError("health requires an active local OID and 0 < HP <= max HP <= 65535")
    setup = struct.pack(">II", 70000, 100000) + original[8:]
    return [
        ("health-setup", 0x05, setup, (70000, 100000)),
        ("health-limit", 0x14, struct.pack(">HHIB3x", oid, oid, 65535, 65), (65535, 100000)),
        ("health-cross", 0x14, struct.pack(">HHIB3x", oid, oid, 65536, 65), (65536, 100000)),
        ("health-restore", 0x05, original, (hp, maximum)),
    ]


def run(capture, log, timeout, field="armor"):
    server = Tail(capture)
    history = server.read()
    if any("Stop" in row for row in history):
        raise ValueError("capture already stopped")
    health = field == "health"
    init = [row for row in history if row["Opcode"] == 0x88]
    oid = 0
    if init:
        oid, = struct.unpack(">H", bytes.fromhex(init[-1]["Hex"]))
        history = [row for row in history if row["Sequence"] > init[-1]["Sequence"]]
    elif field != "armor":
        raise ValueError("enable ProtocolProbe:FieldTrials before login; missing local OID")
    sources = [row for row in history if row["Opcode"] == (0x05 if health else 0x46)]
    if not sources or sources[-1]["Stage"] is None:
        raise ValueError("need an enabled trial and a successful initial packet; enter the world first")
    previous = sources[-1]
    connection = UUID(previous["Connection"])
    original = bytes.fromhex(previous["Hex"])
    steps = health_steps(original, oid) if health else stats_steps(original, field)
    if health and any(row["Opcode"] == 0x14 and row["Sequence"] > previous["Sequence"]
                      and struct.unpack_from(">H", bytes.fromhex(row["Hex"]), 2)[0] == oid
                      for row in history):
        raise ValueError("a more recent hit invalidated the health baseline")
    client = Tail(log, client=True)
    last_seq = None
    prior_hp = struct.unpack_from(">II", original) if health else None
    for stage, opcode, expected, target in steps:
        seq = int(previous["Sequence"])
        marker = Path(f"{capture}.{connection}.{seq}.{stage}")
        print(f"Request {stage}: {target if health else describe(target)}", flush=True)
        packet = event = None
        intermediate = False
        marker.touch(mode=0o600, exist_ok=False)
        try:
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                for row in server.read():
                    if "Stop" in row:
                        raise ValueError(f"capture stopped: {row['Stop']}")
                    if UUID(row["Connection"]) != connection:
                        raise ValueError("connection changed")
                    if row["Opcode"] == 0x88:
                        raise ValueError("player reinitialized")
                    if row["Opcode"] not in ((0x05, 0x14) if health else (0x46,)):
                        continue
                    if row["Opcode"] == 0x14 and struct.unpack_from(">H", bytes.fromhex(row["Hex"]), 2)[0] != oid:
                        continue
                    if packet or row["Opcode"] != opcode or row["Sequence"] <= seq or row["Stage"] != stage:
                        raise ValueError("unexpected or competing write: " + decode(row))
                    if bytes.fromhex(row["Hex"]) != expected:
                        raise ValueError("unexpected bytes: " + decode(row))
                    packet = row
                for entry in client.read():
                    if entry == "ready":
                        raise ValueError("addon reloaded")
                    if entry.startswith("stats|") == health:
                        continue
                    current, values = observe(entry)
                    if last_seq is not None and current != last_seq + 1:
                        raise ValueError("client event sequence gap")
                    last_seq = current
                    if health and not entry.startswith("hp|"):
                        continue  # all non-stats events share one sequence
                    if event is not None:
                        raise ValueError("ambiguous duplicate callback")
                    if health:
                        values = values[:2]
                        # HP and maximum are updated independently. Accept only a single
                        # intermediate snapshot with one old field and one new field.
                        if (opcode == 0x05 and not intermediate and values != target and
                                values in ((prior_hp[0], target[1]), (target[0], prior_hp[1]))):
                            intermediate = True
                            continue
                    if values != target:
                        raise ValueError(f"{stage}: client reported {values}, expected {target}")
                    event = current
                if packet and event:
                    print(f"  server #{packet['Sequence']} / client {'hp' if health else 'stats'} #{event}: {decode(packet)}", flush=True)
                    previous = packet
                    if health:
                        prior_hp = target
                    break
                time.sleep(0.05)
            else:
                raise ValueError(f"{stage} timeout: write={bool(packet)}, event={bool(event)}")
        finally:
            marker.unlink(missing_ok=True)
    print(f"Observed {field} steps and restoration in both streams. Association is by isolated step, not a client packet ID.")


def inspect_capture(capture, log, show_hex):
    server = Tail(capture)
    client = Tail(log, client=True) if log else None
    if client:
        print("Watching new client events alongside server history and new writes. File arrival order only.")
    while True:
        for row in server.read():
            if "Stop" in row:
                print("Stopped:", row["Stop"])
                return
            print("server", row["WrittenAt"], f"#{row['Sequence']}", row["Stage"] or "", decode(row), flush=True)
            if show_hex:
                print(" ", bytes.fromhex(row["Hex"]).hex(" "), flush=True)
        if not client:
            return
        for event in client.read():
            print("client", describe_event(event), flush=True)
        time.sleep(0.1)


def file_argument(value):
    if not value.strip():
        raise argparse.ArgumentTypeError("empty file path; check that the shell variable is set in this terminal")
    path = Path(value)
    if path.is_dir():
        raise argparse.ArgumentTypeError(f"expected a file, got directory: {path}")
    return path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("capture", type=file_argument)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--armor", metavar="PROBE_LOG", type=file_argument, help="actively request A/B/A; default is read-only")
    for name in ("dps", "battle", "renown", "health", "fields"):
        mode.add_argument("--" + name, metavar="PROBE_LOG", type=file_argument,
                          help="run all four field trials" if name == "fields" else f"run the {name} display trial")
    mode.add_argument("--follow", metavar="PROBE_LOG", type=file_argument, help="show new client events and follow server writes")
    parser.add_argument("--hex", action="store_true")
    args = parser.parse_args()
    try:
        active = False
        for field in ("armor", "dps", "battle", "renown", "health"):
            log = getattr(args, field) or (args.fields if field != "armor" else None)
            if log:
                active = True
                run(args.capture, log, timeout=5, field=field)
        if not active:
            inspect_capture(args.capture, args.follow, args.hex)
    except KeyboardInterrupt:
        return 130
    except (ValueError, OSError, KeyError, IndexError, TypeError, struct.error) as error:
        print(f"Inconclusive: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
