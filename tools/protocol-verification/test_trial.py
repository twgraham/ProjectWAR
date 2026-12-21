import argparse
import codecs
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from uuid import uuid4

import probe
import trial


class TrialTests(unittest.TestCase):
    def test_empty_or_directory_argument(self):
        with self.assertRaisesRegex(argparse.ArgumentTypeError, "shell variable"):
            trial.file_argument("")
        with self.assertRaisesRegex(argparse.ArgumentTypeError, "directory"):
            trial.file_argument(".")
        self.assertEqual(trial.file_argument(str(self.log)), self.log)

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.capture = Path(folder.name) / "capture.jsonl"
        self.log = Path(folder.name) / "probe.log"
        self.connection = str(uuid4())
        self.log.write_bytes(codecs.BOM_UTF16_LE + "WTP1|stats|1|500|2|1|1|END\r\n".encode("utf-16-le"))
        self.write(1, "normal", 2)
        self.seq = 1

    def write(self, seq, stage, armor):
        row = {"Connection": self.connection, "Sequence": seq, "Stage": stage, "Opcode": 70,
               "Hex": f"150001F4{armor:04X}0101" + "00" * 64}
        with self.capture.open("a") as file:
            file.write(json.dumps(row) + "\n")

    def respond(self, delay, fault=None):
        stage = ("baseline", "change", "restore")[self.seq - 1]
        marker = Path(f"{self.capture}.{self.connection}.{self.seq}.{stage}")
        self.assertTrue(marker.exists())
        self.seq += 1
        armor = 3 if stage == "change" else 2
        if fault == "disconnect":
            with self.capture.open("a") as file:
                file.write('{"Stop":"disconnected"}\n')
            return
        self.write(self.seq, stage, armor)
        if fault == "competing":
            self.write(self.seq + 1, "normal", 2)
        event = f"WTP1|stats|{self.seq}|500|{armor}|1|1|END\r\n"
        if fault == "duplicate":
            event *= 2
        if fault == "mismatch":
            event = event.replace("|500|", "|600|")
        with self.log.open("ab") as file:
            file.write(event.encode("utf-16-le"))

    def test_step_barriers(self):
        with patch("trial.time.sleep", side_effect=self.respond):
            trial.run(self.capture, self.log, 1)
        self.assertEqual(self.seq, 4)

    def test_distinct_stats_and_cap(self):
        original = bytes.fromhex("150001F400020101" + "00" * 64)
        for field, values in (("dps", (436, 2, 1, 1)), ("battle", (500, 2, 2, 1)),
                              ("renown", (500, 2, 1, 2))):
            a, b, restored = trial.stats_steps(original, field)
            self.assertEqual(a[2], restored[2])
            self.assertEqual(b[3], values)
        capped = original[:6] + bytes([40]) + original[7:]
        self.assertEqual(trial.stats_steps(capped, "battle")[1][3][2], 39)

    def exercise_health(self, cross):
        original = "000001C2000001F400B400FA002D0E10"
        def packet(stage, opcode, data):
            self.seq += 1
            with self.capture.open("a") as file:
                file.write(json.dumps({"Connection": self.connection, "Sequence": self.seq,
                                       "Stage": stage, "Opcode": opcode, "Hex": data}) + "\n")
        packet("oid-only", 136, "1234")
        packet("normal", 5, original)
        responses = iter([
            ("health-setup", 5, "00011170000186A000B400FA002D0E10",
             ["hp|1|450|100000|?", "hp|2|70000|100000|?"]),
            ("health-limit", 20, "123412340000FFFF41000000", ["ap|3|180|250|?", "hp|4|65535|100000|?"]),
            ("health-cross", 20, "123412340001000041000000", [f"hp|5|{cross}|100000|?"]),
            ("health-restore", 5, original, ["hp|6|65536|500|?", "hp|7|450|500|?"]),
        ])
        def respond(_):
            stage, opcode, data, events = next(responses)
            self.assertTrue(Path(f"{self.capture}.{self.connection}.{self.seq}.{stage}").exists())
            packet(stage, opcode, data)
            with self.log.open("ab") as file:
                for event in events:
                    file.write(f"WTP1|{event}|END\r\n".encode("utf-16-le"))
        with patch("trial.time.sleep", side_effect=respond):
            trial.run(self.capture, self.log, 1, "health")

    def test_health_transition_and_restore(self):
        self.exercise_health(65536)

    def test_truncation_fails_verification(self):
        with self.assertRaisesRegex(ValueError, "health-cross"):
            self.exercise_health(0)

    def test_health_guard(self):
        with self.assertRaises(ValueError):
            trial.health_steps(bytes(16), 1)
        with self.assertRaises(ValueError):
            trial.health_steps(bytes.fromhex("000001C2000001F400B400FA002D0E10"), 0)

    def test_inconclusive(self):
        for fault in ("disconnect", "competing", "duplicate", "mismatch"):
            with self.subTest(fault=fault):
                self.seq = 1
                self.capture.unlink()
                self.write(1, "normal", 2)
                with patch("trial.time.sleep", side_effect=lambda delay: self.respond(delay, fault)):
                    with self.assertRaises(ValueError):
                        trial.run(self.capture, self.log, 1)
                self.assertFalse(list(self.capture.parent.glob("*.baseline")))

    def test_stale_log_does_not_satisfy_missing_response(self):
        with patch("trial.time.monotonic", side_effect=[0, 0, 2]), patch("trial.time.sleep"):
            with self.assertRaisesRegex(ValueError, "timeout"):
                trial.run(self.capture, self.log, 1)

    def test_additional_events_and_decoder(self):
        messages = ["hp|1|70000|80000|?", "ap|2|150|250|?", "morale|3|25|1|?",
                    "combat|4|0|?|?", "target|5|?|123|2"]
        text = "".join(f"WTP1|{msg}|END\r\n" for msg in messages)
        self.assertEqual(list(probe.records([text.encode("utf-16-le")])), messages)
        self.assertIn("hp=70000", trial.decode({"Opcode": 20, "Hex": "123456780001117032000000"}))
        self.assertIn("flags=0x04", trial.decode({"Opcode": 94, "Hex": "000000010400"}))
