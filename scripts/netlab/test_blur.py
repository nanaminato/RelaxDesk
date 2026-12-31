import unittest

from unittest.mock import Mock

from intel_report import backend

from blur import Frame, avc_refresh, check_routes, events, longest_break, lost_recovery, queue_events, refreshes


def frame(n, key=False, forced=False, step=None, matched=True):
    return Frame(n, step or n, "motion" if step is None else "cached", key, forced,
                 key and not forced and matched, 19, 4096, 20000000, n * 17, 2000, 60, matched, 0)


def sample(ms, step, mae):
    return ms, step, 0, 0, mae, mae


class BlurEvents(unittest.TestCase):
    def test_intel_comparison_rejects_hidden_fallback(self):
        mft = dict(encoder="Intel", gop_frames="7200")
        ff = dict(encoder="FFmpeg-h264_qsv-dynamic", gop_frames="unknown")
        vpl = dict(encoder="oneVPL-h264", gop_frames="unknown")
        self.assertEqual(backend([ff, ff], "Q"), "dynamic")
        self.assertEqual(backend([vpl], "Q"), "vpl")
        self.assertEqual(backend([mft], "G120"), "MFT")
        for group, configs in [("Q", []), ("Q", [mft]), ("Q", [ff, vpl]), ("Q", [ff, mft]),
                               ("G120", [dict(mft, gop_frames="180")])]:
            with self.assertRaises(ValueError):
                backend(configs, group)

    def test_loss_requires_two_damaged_keys_then_independent_restart(self):
        video = dict(damagedFrames=[2, 4, 6], damagedFragments=5)
        frames = {n: frame(n, n in (4, 6, 8), n in (4, 6, 8)) for n in range(1, 10)}
        result = lost_recovery(video, frames, {1: 50, 8: 1000}, [8])
        self.assertEqual(result["recoveryGap"], 950)
        for released in ({1: 50}, {1: 50, 6: 500, 8: 900}, {1: 50, 7: 600, 8: 900}):
            with self.assertRaises(ValueError):
                lost_recovery(video, frames, released, [8])
        with self.assertRaises(ValueError):
            lost_recovery(dict(video, damagedFragments=4), frames, {1: 50, 8: 900}, [8])

    def test_recovery_point_cannot_replace_an_idr(self):
        lines = ["lab_blur avc 1 bootstrap=1 recovery=-1",
                 "lab_blur avc 2 bootstrap=0 recovery=3840",
                 "lab_blur avc 3 bootstrap=1 recovery=-1"]
        frames = [frame(1, True, True), frame(2), frame(3, True, True)]
        result = avc_refresh(lines, frames, {1, 2})
        self.assertEqual(result["recoveryPoints"], [[2, 29]])
        self.assertEqual(result["releasedForcedIdr"], [1])
        detailed = [lines[0] + " instance=1 request=1", lines[1] + " instance=1 request=0",
                    lines[2] + " instance=2 request=0"]
        result = avc_refresh(detailed, frames, {1, 2, 3})
        self.assertEqual(result["requestedIdr"], [1])
        self.assertEqual(result["rebuiltIdr"], [3])
        self.assertEqual(avc_refresh([], frames, {}), {})
        with self.assertRaises(ValueError):
            avc_refresh(lines, [frame(2, True)], {2})
        with self.assertRaises(ValueError):
            avc_refresh(lines + lines, frames, {})

    def test_auto_requires_ordered_independent_starts_and_per_release_path(self):
        paths = [dict(path=p, seq=n, revision=n, ms=n * 15 - 100)
                 for n, p in [(1, "UDP"), (3, "TCP/TLS"), (5, "UDP")]]
        frames = {n: frame(n, n % 2 == 1) for n in range(1, 7)}
        video = dict(initialPath="UDP", paths=paths, stamps=[2, 3, 4, 6])
        sent = {n: (0, 0, 0, "TCP/TLS" if 3 <= n <= 4 else "UDP", 0) for n in frames}
        self.assertEqual(check_routes(video, frames, sent), [1, 2, 1])
        self.assertEqual(check_routes(dict(video, stamps=[3, 4]), frames, sent), [0, 2, 0])
        with self.assertRaises(ValueError):
            check_routes(dict(video, initialPath="TCP/TLS", paths=[dict(paths[0], revision=0)]), frames, sent)
        for change in [dict(seq=1), dict(revision=0), dict(ms=-200), dict(seq=4), dict(path="UDP")]:
            with self.assertRaises(ValueError):
                check_routes(dict(video, paths=[paths[0], dict(paths[1], **change), paths[2]]), frames, sent)
        sent[4] = sent[2]
        with self.assertRaises(ValueError):
            check_routes(video, frames, sent)

    def test_break_does_not_count_held_old_surface_as_recovery(self):
        rows = longest_break([frame(1), frame(2), frame(3, True, True), frame(4)],
                             {1: 10, 3: 2010, 4: 2110},
                             [sample(2020, 1, 1), sample(2040, 3, 3), sample(2120, 4, 1)])
        self.assertEqual(rows, dict(at=10, gap=2000, after=3, usable=2030, clear=2110))

    def test_terminal_break_is_censored_and_no_release_pair_is_unknown(self):
        self.assertIsNone(longest_break([frame(1)], {1: 0}, []))
        result = longest_break([frame(1), frame(2)], {1: 0, 2: 100}, [sample(102, 2, 6)])
        self.assertIsNone(result["usable"])
        self.assertIsNone(result["clear"])

    def test_key_stall_window_excludes_warmup_and_later_refresh(self):
        frames = [frame(n, key=n in (21, 25, 38), forced=n in (25, 38)) for n in range(20, 40)]
        log = Mock()
        log.read_text.return_value = "\n".join([
            "lab_blur hold 1 280", "lab_blur stale 2 355000", "lab_blur hold 21 280",
            "lab_blur gate 21 400000", "lab_blur stale 23 301000", "lab_blur stale 38 450000"])
        row = queue_events(log, frames, {22: 100, 24: 350, 38: 500},
                           [sample(100, 22, 1), sample(200, 23, 7),
                            sample(350, 24, 5), sample(500, 38, 6)], 1)
        self.assertEqual(row["stale"], 2)
        self.assertEqual(row["gateMs"], 400)
        self.assertEqual(row["stalls"], [dict(seq=21, delayMs=280, gateUs=400000, stale=1, forced=1,
                                             observed=2, severeMs=150)])

    def test_no_sample_in_key_window_is_not_a_zero_error_result(self):
        log = Mock()
        log.read_text.return_value = "lab_blur hold 1 280"
        row = queue_events(log, [frame(1), frame(2)], {1: 100, 2: 300}, [sample(100, 1, 2)], 1)
        self.assertIsNone(row["stalls"][0]["severeMs"])

    def test_prediction_hold_records_elapsed_time_and_excludes_warmup(self):
        log = Mock()
        log.read_text.return_value = "\n".join([
            "lab_blur deadline 1 85000 4500", "lab_blur prediction_hold 8 2100",
            "lab_blur deadline 8 41000 2001", "lab_blur gate 8 1985000"])
        row = queue_events(log, [frame(7), frame(8), frame(9)], {7: 100, 9: 2400}, [], 3)
        self.assertEqual(row["predictionHolds"], {8: 2100})
        self.assertEqual(row["deadlines"], {8: 2001})
        self.assertEqual(row["stale"], 0)

    def test_refresh_uses_last_release_and_stops_at_next_key(self):
        segment = [frame(1), frame(2), frame(3, True, True), frame(4), frame(5, True, True), frame(6)]
        rows = refreshes(segment, {1: 5, 3: 106, 4: 136, 5: 151, 6: 180},
                         [sample(110, 3, 5), sample(189, 6, 1)])
        self.assertEqual(rows, [dict(seq=3, gap=101, clear=None), dict(seq=5, gap=15, clear=38)])

    def test_duplicate_step_and_cached_output(self):
        segment = [frame(1, True), frame(2, step=1), frame(3)]
        result = events(segment, {1: 5, 2: 30, 3: 500},
                        [sample(8, 1, 3), sample(50, 1, 3), sample(91, 1, 1), sample(500, 3, 1)], 1)
        self.assertEqual((result["lowK"], result["recovery50"], result["lowMs"]), (1, 83, 83))
        self.assertEqual(result["repeats"], 2)

    def test_unreleased_and_unmatched_keys_are_unknown(self):
        result = events([frame(1, True), frame(2, True, matched=False), frame(3)], {2: 50, 3: 90},
                        [sample(30, 1, 3), sample(52, 2, 2), sample(95, 3, 1)], 1)
        self.assertEqual((result["unknown"], result["lowK"], result["lowMs"]), (2, 0, 0))

    def test_missed_recovery_key_separates_episodes(self):
        result = events([frame(1, True), frame(2, True, True), frame(3), frame(4)],
                        {1: 8, 2: 30, 3: 36, 4: 90},
                        [sample(10, 1, 2), sample(45, 3, 6), sample(95, 4, 1)], 1)
        self.assertEqual((result["naturalMs"], result["forcedMs"], result["severeMs"]), (35, 50, 50))
        self.assertEqual(result["censored"], 1)
        self.assertIsNone(result["recovery95"])

    def test_recovery_outside_encoder_window_and_right_boundary(self):
        result = events([frame(1, True), frame(2), frame(3), frame(4, True)],
                        {1: 5, 2: 85, 3: 360, 4: 945},
                        [sample(12, 1, 3), sample(88, 2, 2), sample(365, 3, 1), sample(955, 4, 2)], 1)
        self.assertEqual((result["recovery95"], result["censored"], result["pLowMs"]), (353, 1, 277))


if __name__ == "__main__":
    unittest.main()
