import unittest

from compare_viewer_network import evaluate, tolerance
from analyze_viewer_network import PHASES


def run(viewer, fps):
    values = {phase: dict(fps=fps, freezeMs=10, firstUdpMs=10, rttP95Ms=10,
                          qualitySeconds=[[1280, 720, 30, 8000000]] * PHASES[phase]) for phase in PHASES}
    return dict(networkProfile="B", viewerVariant=viewer, failures=[], coverage=[], phases=values)


def pair(fps=20):
    return run("wpf", 20), run("avalonia", fps)


class PairedNetwork(unittest.TestCase):
    def test_tolerances(self):
        self.assertEqual(tolerance("fps", 20), 1)
        self.assertEqual(tolerance("freezeMs", 10), 100)
        self.assertEqual(tolerance("freezeMs", 1200), 120)
        self.assertEqual(tolerance("firstUdpMs", 100), 200)
        self.assertEqual(tolerance("rttP95Ms", 20), 10)
        self.assertEqual(evaluate([pair(19)] * 3)["performance"], "PASS")

    def test_repeat(self):
        self.assertTrue(evaluate([pair(), pair(), pair(18)])["repeat"])
        self.assertEqual(evaluate([pair()] * 5 + [pair(18)])["performance"], "PASS")
        self.assertEqual(evaluate([pair()] * 2 + [pair(18)] * 4)["performance"], "FAIL")

    def test_unstable(self):
        pairs = [pair() for _ in range(6)]
        pairs[0][0]["phases"]["baseline"]["fps"] = 10
        self.assertEqual(evaluate(pairs)["performance"], "INCONCLUSIVE")

    def test_no_retest_for_failure_or_bypass(self):
        pairs = [pair() for _ in range(3)]
        pairs[1][1]["coverage"].append("bypass")
        self.assertFalse(evaluate(pairs)["repeat"])
        self.assertEqual(evaluate(pairs)["performance"], "INCONCLUSIVE")
        pairs[0][1]["failures"].append("control disconnected")
        self.assertEqual(evaluate(pairs)["performance"], "FAIL")

    def test_mid_phase_downgrade_despite_matching_final_quality(self):
        pairs = [pair() for _ in range(3)]
        trace = pairs[0][1]["phases"]["impaired"]["qualitySeconds"]
        trace[4:16] = [[1280, 720, 22, 6000000]] * 12
        trace[10] = None
        result = evaluate(pairs)
        self.assertEqual(result["performance"], "INCONCLUSIVE")
        tier = result["quality"][0]["impaired"]["targetBps"]
        self.assertEqual(tier, dict(comparable=44, lower=11, longest=6))

    def test_missing_file_progress(self):
        pairs = [pair() for _ in range(3)]
        for a, b in pairs:
            a["networkProfile"] = b["networkProfile"] = "files"
        self.assertEqual(evaluate(pairs)["performance"], "INCONCLUSIVE")

    def test_wrong_pair(self):
        with self.assertRaises(ValueError):
            evaluate([pair()[::-1]] * 3)


if __name__ == "__main__":
    unittest.main()
