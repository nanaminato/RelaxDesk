import unittest
import json

from analyze_viewer_network import analyze, check_interruptions, PHASES, file_evidence


class NetworkEvidence(unittest.TestCase):
    def test_interruption_survives_successful_reconnect(self):
        result = dict(viewerVariant="avalonia", networkProfile="B", failures=[])
        event = json.dumps(dict(result, pid=42, failure="IOException")).encode()
        check_interruptions(result, event, 42)
        self.assertEqual(result["failures"], ["session interrupted: IOException"])
        with self.assertRaises(ValueError):
            check_interruptions(result, event, 43)

    def setUp(self):
        self.rows = []
        begin = 0
        for name, seconds in PHASES.items():
            fault = name == "impaired"
            end = begin + seconds * 1000
            samples = []
            for ms in range(begin + 200, end, 1000):
                samples.append(dict(ms=ms, Sequence=ms, VideoGeneration=1, revision=0,
                                    Width=1280, Height=720, quality={"Bitrate": 1000000, "FramesPerSecond": 30}, KeyFrame=False,
                                    hardware=True, sameSession=True, codec="H264", transport="UDP", bytes=1000))
                samples.append(dict(ms=ms+20, rtt=60 if fault else 1))
            def counters(total):
                charged = total if fault else 0
                relay = dict(endpoint="127.0.0.1:1", host="127.0.0.1:2", DownstreamBytes=total,
                             UpstreamBytes=total, ReceivedPackets=total//100, Dropped=charged//5000,
                             DelayQueueDrops=0, DelayedPackets=charged//100-charged//5000,
                             QueueMs=(charged//100-charged//5000)*60, ChargedBytes=charged)
                return dict(udp=[relay], tcp=dict(DownstreamBytes=0, ChargedBytes=0), ChargedBytes=charged,
                            impaired=fault, WaitMs=charged/100)
            self.rows.append(dict(begin=begin, end=end, phase=name, viewerVariant="wpf", networkProfile="B",
                                  controlSamples=[dict(ms=t, UpstreamBytes=t, DownstreamBytes=t,
                                                       Closed=False, hostExited=False)
                                                  for t in range(begin, end + 1, 1000)],
                                  samples=samples, before=counters(0), after=counters(seconds*1000)))
            begin = end

    def test_control_link_close_is_not_hidden_by_frame_progress(self):
        self.rows[1]["controlSamples"][-1]["Closed"] = True
        self.assertTrue(analyze(self.rows)["failures"])

    def test_control_counter_regression(self):
        self.rows[1]["controlSamples"][-1]["DownstreamBytes"] = 0
        with self.assertRaises(ValueError):
            analyze(self.rows)

    def test_control_monitor_gap(self):
        del self.rows[1]["controlSamples"][2:8]
        self.assertTrue(analyze(self.rows)["coverage"])

    def test_edges(self):
        result = analyze(self.rows)
        self.assertFalse(result["coverage"] or result["failures"])
        self.rows[-1]["samples"] = self.rows[-1]["samples"][:-6]
        self.assertEqual(analyze(self.rows)["phases"]["recovery"]["freezeMs"], 3800)

    def test_bypass(self):
        self.rows[1]["after"]["udp"][0]["DownstreamBytes"] = 0
        self.assertTrue(analyze(self.rows)["coverage"])

    def test_no_loss(self):
        self.rows[1]["after"]["udp"][0]["Dropped"] = 0
        self.assertIn("IMPAIRMENT_NOT_APPLIED", analyze(self.rows)["coverage"])

    def test_control_without_frames(self):
        self.rows[1]["samples"] = self.rows[1]["samples"][1::2]
        self.assertTrue(analyze(self.rows)["failures"])

    def test_frames_without_control(self):
        self.rows[1]["samples"] = self.rows[1]["samples"][::2]
        self.assertTrue(analyze(self.rows)["failures"])

    def test_control_replacement(self):
        self.rows[-1]["samples"][0]["sameSession"] = False
        self.assertTrue(analyze(self.rows)["failures"])

    def test_repeated_frame(self):
        samples = self.rows[0]["samples"]
        samples[2]["Sequence"] = samples[0]["Sequence"]
        self.assertTrue(analyze(self.rows)["failures"])

    def test_file_progress(self):
        job = dict(verified=True, CompletedBytes=4194304,
                   progress=[dict(ms=12500, CompletedBytes=0, TotalBytes=4194304, Failed=0, Completed=0),
                             dict(ms=13500, CompletedBytes=1234, TotalBytes=4194304, Failed=0, Completed=0),
                             dict(ms=14500, CompletedBytes=4194304, TotalBytes=4194304, Failed=0, Completed=1)])
        self.assertEqual(file_evidence(job, 12000, 57000)["completionMs"], 2500)
        with self.assertRaises(ValueError):
            file_evidence(job | dict(verified=False), 12000, 57000)
        with self.assertRaises(ValueError):
            file_evidence(job, 12000, 13000)

    def test_missing_recovery(self):
        with self.assertRaises(ValueError):
            analyze(self.rows[:2])


if __name__ == "__main__":
    unittest.main()
