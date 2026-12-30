import unittest

from video import check_weak_interval, minute_windows, refinement, traffic
from compare_video import compare


class VideoPairs(unittest.TestCase):
    def test_weak_interval_requires_two_timely_transitions(self):
        check_weak_interval([22031, 24080])
        for times in ([], [22000], [21000, 23000], [22000, 23000], [22000, 25001], [22000, 24000, 26000]):
            with self.assertRaises(ValueError):
                check_weak_interval(times)

    def test_peak_exact_boundary_and_both_directions(self):
        rows = [(0, 2, 0, 0, 0, 4), (50_000_000, 3, 0, 0, 0, 2), (100_000_000, 3, 0, 0, 0, 9)]
        self.assertEqual(traffic(rows), (3, {2: 4, 3: 11}, 11, .1))
        with self.assertRaises(ValueError):
            traffic(rows[1:])

    def test_matched_budget_and_zero_baseline(self):
        base = dict(run="a", seconds=90, budget=0, bps=2_000_000, total=1000, freeze=0,
                    p95=10, p99=20, max=45, fps=30, relativeAgeP99=35, decodeP99=4, over100PerMinute=0)
        candidate = dict(base, run="b", budget=6, bps=1_880_000, total=1030, freeze=.2, p99=21)
        row = compare(base, candidate)
        self.assertTrue(row["within3Pct"])
        self.assertIsNone(row["freezePct"])
        self.assertEqual((row["freezePoints"], row["p99Ms"]), (.2, 1))
        self.assertFalse(compare(base, dict(candidate, total=1031))["within3Pct"])
        for key, value in (("bps", 2_000_000), ("seconds", 14), ("device", "other"), ("event", "late"), ("chartSamples", 3)):
            with self.assertRaises(ValueError):
                compare(base, dict(candidate, **{key: value}))


class RefinementTests(unittest.TestCase):
    def test_freeze_allowance_spans_minute_boundaries(self):
        windows = list(minute_windows([59950, 60150], 180))
        self.assertEqual([w["freeze"] for w in windows], [99.75, 99.75, 100])

    def test_full_minutes_and_no_double_counting(self):
        windows = list(minute_windows([0, 59999, 60000, 120001], 121))
        self.assertEqual([w["frames"] for w in windows], [2, 1])
        self.assertEqual(windows[1]["worst"], 60000)
        self.assertAlmostEqual(windows[1]["freeze"], 99.833)

    def setUp(self):
        self.lines = [f"lab_sample {i} {i} motion 100" for i in range(1, 25)]
        self.lines.extend(["lab_sample 25 24 cached 45", "lab_sample 26 24 refresh 500"])
        self.lines.extend(f"lab_sample {i+2} {i} motion 100" for i in range(25, 49))
        self.report = dict(seconds=4, stamps=[1, 2, 25, 26, 27, 28], presents=[10, 40, 800, 900, 2010, 2050])

    def test_idle_refresh_and_repeated_source(self):
        self.assertEqual(refinement(self.lines, self.report),
                         dict(source=48, moved=4, cached=1, cachedBytes=45, motionP99=40, stops=1))

    def test_invalid_source(self):
        for trace in (self.lines[1:], self.lines + self.lines[:1], self.lines[:-1], self.lines[:24] + self.lines[25:]):
            with self.assertRaises(ValueError):
                refinement(trace, self.report)

    def test_only_whole_cycles(self):
        self.lines.append("lab_sample 51 49 motion 100")
        self.report["stamps"].append(51)
        self.report["presents"].append(3998)
        self.assertEqual(refinement(self.lines, self.report)["moved"], 4)
        self.assertEqual(refinement([], self.report), {})


if __name__ == "__main__":
    unittest.main()
