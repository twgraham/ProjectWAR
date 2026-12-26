import codecs
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import probe


PAYLOAD = "150304D212341F22" + "".join(f"{i:02X}{256+i:04X}" for i in range(1, 22)) + "00"
STATS = "WTP1|stats|1|1234|4660|31|34|END"


class ProbeTests(unittest.TestCase):
    def test_live_log_shape_preserves_repeated_values_after_ready(self):
        # First Wine trial, with timestamps removed. The watcher started after ready.
        prefix = "[00/00/00][00:00:00] Stats"
        ready = codecs.BOM_UTF16_LE + f"{prefix}WTP1|ready|END\r\n".encode("utf-16-le")
        self.assertEqual(len(ready), 86)
        updates = "".join(f"{prefix}WTP1|stats|{i}|500|2|1|1|END\r\n" for i in (1, 2))
        with TemporaryDirectory() as folder:
            path = Path(folder) / "WarTestProbe.log"
            path.write_bytes(ready)

            def append(_):
                self.assertEqual(path.stat().st_size, len(ready))
                with path.open("ab") as file:
                    file.write(updates.encode("utf-16-le"))

            with patch("probe.time.sleep", side_effect=append):
                events = probe.records(probe.chunks(path, True, 1))
                self.assertEqual(probe.observe(next(events)), (1, (500, 2, 1, 1)))
                self.assertEqual(probe.observe(next(events)), (2, (500, 2, 1, 1)))
                events.close()

    def test_fragmented_unicode_and_log_prefixes(self):
        text = f"[time] WTP1|ready|END\r\n[1] {STATS}\r\nWTP1|stats|2|"
        data = codecs.BOM_UTF16_LE + text.encode("utf-16-le")
        records = list(probe.records(bytes([b]) for b in data))
        self.assertEqual(records, ["ready", "stats|1|1234|4660|31|34"])
        self.assertEqual(probe.observe(records[1]), (1, probe.header(PAYLOAD)))

    def test_missing_is_distinct_from_zero(self):
        self.assertEqual(probe.observe("stats|2|?|0|?|0"), (2, (None, 0, None, 0)))

    def test_wrong_payload_shape(self):
        for value in ("46" + PAYLOAD, PAYLOAD[:-2], "14" + PAYLOAD[2:]):
            with self.assertRaises(ValueError):
                probe.header(value)

    def test_archive_match_mismatch_and_live_stale_exclusion(self):
        with TemporaryDirectory() as folder:
            path = Path(folder) / "WarTestProbe.log"
            path.write_bytes(codecs.BOM_UTF16_LE + STATS.encode("utf-16-le"))
            args = [str(path), "--payload", PAYLOAD]
            self.assertEqual(probe.main(args), 0)
            self.assertEqual(probe.main([*args, "--watch", "--timeout", "0.01"]), 2)
            self.assertEqual(probe.main([*args[:-1], PAYLOAD.replace("1234", "4321", 1)]), 1)

    def test_watch_started_mid_code_unit_reads_next_callback(self):
        with TemporaryDirectory() as folder:
            path = Path(folder) / "WarTestProbe.log"
            path.write_bytes(codecs.BOM_UTF16_LE + b"\n")

            def append(_):
                with path.open("ab") as file:
                    file.write(b"\x00" + STATS.encode("utf-16-le"))

            with patch("probe.time.sleep", side_effect=append):
                events = probe.records(probe.chunks(path, True, 1))
                self.assertEqual(next(events), "stats|1|1234|4660|31|34")
                events.close()

    def test_watch_accepts_only_newly_appended_event(self):
        with TemporaryDirectory() as folder:
            path = Path(folder) / "WarTestProbe.log"
            path.write_bytes(codecs.BOM_UTF16_LE + STATS.encode("utf-16-le"))
            def append(_):
                with path.open("ab") as file:
                    file.write(STATS.replace("stats|1", "stats|2").encode("utf-16-le"))
            with patch("probe.time.sleep", side_effect=append):
                events = probe.records(probe.chunks(path, True, 1))
                self.assertEqual(next(events), "stats|2|1234|4660|31|34")
                events.close()
