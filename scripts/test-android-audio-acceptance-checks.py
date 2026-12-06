import importlib.util
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

script = Path(__file__).with_name("test-android-audio-acceptance.py")
spec = importlib.util.spec_from_file_location("android_audio_acceptance", script)
acceptance = importlib.util.module_from_spec(spec)
spec.loader.exec_module(acceptance)


def event(stamp, tag, payload):
    return f"{stamp}.000 1234 5678 I {tag}: {payload}"


class AcceptanceTest(unittest.TestCase):
    def test_drop_cycle_removes_marker_before_waiting_for_return(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            log, drop_file = root / "run.log", root / "drop"
            args = SimpleNamespace(log=log, drop_file=drop_file, run="case", connect_timeout=2)
            lines = [
                event(100, "RelaxDeskAcceptance", "run=case event=run-start"),
                event(101, "RelaxDesk", "audio_first_write correlation_id=A transport=QUIC-Datagram"),
            ]
            log.write_text("\n".join(lines), encoding="utf-8")

            def marker(_, name):
                if name == "switch-start":
                    lines.append(event(112, "RelaxDeskAcceptance", "run=case event=switch-start"))
                log.write_text("\n".join(lines), encoding="utf-8")

            naps = []

            def sleep(seconds):
                naps.append(seconds)
                if seconds == 20:
                    self.assertTrue(drop_file.exists())
                    lines.extend([
                        event(115, "RelaxDesk", "audio_first_write correlation_id=A transport=TCP-TLS"),
                        event(150, "RelaxDesk", "audio_first_write correlation_id=A transport=QUIC-Datagram"),
                    ])
                    log.write_text("\n".join(lines), encoding="utf-8")
                else:
                    self.assertFalse(drop_file.exists())

            with patch.object(acceptance, "check_device"), patch.object(acceptance, "marker", side_effect=marker) as marks, \
                    patch.object(acceptance.time, "sleep", side_effect=sleep):
                acceptance.drop_cycle(args)
            self.assertEqual(naps, [10, 20, 10])
            self.assertEqual([call.args[1] for call in marks.call_args_list], ["switch-start", "switch-end"])

    def test_switch_does_not_merge_sessions(self):
        lines = [
            event(100, "RelaxDeskAcceptance", "run=case event=run-start"),
            event(101, "RelaxDesk", "audio_first_write correlation_id=A transport=QUIC-Datagram"),
            event(102, "RelaxDeskAcceptance", "run=case event=switch-start"),
            event(103, "RelaxDesk", "audio_first_write correlation_id=A transport=TCP-TLS"),
            event(109, "RelaxDesk", "audio_first_write correlation_id=A transport=QUIC-Datagram"),
            event(111, "RelaxDeskAcceptance", "run=case event=switch-end"),
            event(112, "RelaxDeskAcceptance", "run=case event=run-end"),
        ]
        for stamp, cid, pongs, submissions in ((104, "A", 3, 40), (108, "A", 5, 100), (110, "B", 1, 20)):
            lines.append(event(stamp, "RelaxDeskContinuity", json.dumps({
                "correlation_id": cid, "matched_pongs": pongs, "video_submissions": submissions,
                "video_age_ms": 45, "pong_age_ms": 400, "max_video_gap_ms": 67,
                "video_path": "DirectQuic", "control_path": "DirectTcp", "video_revision": 0
            })))
        report = acceptance.summarize(sorted(acceptance.read_events(lines)), "case")["switch"]
        self.assertFalse(report["checks"]["same_session"])
        self.assertTrue(report["checks"]["one_datagram_fallback_and_return"])
        self.assertEqual(report["matched_pongs_delta"], 2)
        self.assertEqual(report["video_submissions_delta"], 60)

    def test_absent_end_and_missing_samples(self):
        lines = [(1, "RelaxDeskAcceptance", {"run": "case", "event": "run-start"})]
        with self.assertRaises(ValueError):
            acceptance.summarize(lines, "case")
        lines.append((3, "RelaxDeskAcceptance", {"run": "case", "event": "run-end"}))
        report = acceptance.summarize(lines, "case")["whole"]
        self.assertIsNone(report["estimated_submit_skew_ms"])
        self.assertEqual(report["audio_samples"], 0)

    def test_physical_av_is_signed_and_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "pulses.csv"
            path.write_text("video_ms,audio_ms\n100,90\n5000,5030\n", encoding="utf-8")
            result = acceptance.physical_av(path)
        self.assertEqual(result["audio_minus_video_ms"]["min"], -10)
        self.assertEqual(result["absolute_ms"]["p95"], 30)
        self.assertEqual(result["last_minus_first_ms"], 40)


if __name__ == "__main__":
    unittest.main()
