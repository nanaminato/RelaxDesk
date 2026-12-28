import json
import unittest

from relay_report import read_samples, report, VIDEO


def sample(index=1, mode="wss", failed=False):
    row = dict(round=index, side="viewer", mode=mode, rate_mbps=100, delay_ms=20, jitter_ms=0,
               loss_pct=1, up=1200, down=3000, up_drops=12, down_drops=30, tcp=5,
               udp=int(mode == "quic"), exit_code=int(failed))
    if not failed:
        row["sample"] = dict.fromkeys(VIDEO, 1)
        row["sample"].update(last_sequence=180, decoded=170, mode=mode,
                             quic_frames=150 if mode == "quic" else 0, forwarded_udp=row["udp"])
    return row


class RelayReportTests(unittest.TestCase):
    def test_missing_pair_is_retained_but_not_counted(self):
        data = [sample(), sample(mode="quic", failed=True), sample(2), sample(2, "quic")]
        data[0]["sample"]["fps"] = 100
        data[0]["untrusted"] = "sensitive"
        rows = list(read_samples(map(json.dumps, data)))
        self.assertNotIn("sensitive", str(rows))
        self.assertEqual(rows[1]["valid"], 0)
        for group in report(rows):
            if group["side"] == "viewer":
                self.assertEqual((group["pairs"], group["fps"]), (1, 1))

    def test_reject_duplicates_profiles_and_wrong_paths(self):
        for key, value in (("delay_ms", 21), ("udp", 0), ("tcp", 0), ("up", 0)):
            invalid = sample(mode="quic")
            invalid[key] = value
            with self.assertRaises(ValueError):
                list(read_samples(map(json.dumps, [sample(), invalid])))
        with self.assertRaises(ValueError):
            list(read_samples(map(json.dumps, [sample(), sample()])))

    def test_incomplete_or_untrusted_payload(self):
        for key, value in (("last_sequence", 179), ("fps", "untrusted"), ("decoded", 0), ("first_ms", float('nan'))):
            invalid = sample()
            invalid["sample"][key] = value
            with self.assertRaises(ValueError):
                list(read_samples([json.dumps(invalid)]))
