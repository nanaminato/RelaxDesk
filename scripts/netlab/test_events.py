import unittest
from unittest.mock import Mock

from events import VideoEvents


class EventTests(unittest.TestCase):
    def test_mixed_events_do_not_double_count_loss(self):
        loop = Mock()
        loop.time.side_effect = [1, 1.037, 2, 2.038]
        events = VideoEvents("mixed", loop)
        hits = []
        for i in range(1, 502):
            if events.intercept(Mock(), None, None):
                hits.append(i)
                if events.pending is not None:
                    loop.call_later.call_args.args[1]()
        self.assertEqual(hits, [200, 201, 300, 400, 401, 500])
        stats = events.finish()
        self.assertEqual((stats["eventLost"], stats["eventDelayed"], stats["eventMeanMs"]), (4, 2, 37.5))

    def test_burst_counts_packets_at_the_shaped_egress(self):
        events = VideoEvents("burst", None)
        lost = [i for i in range(1, 500) if events.intercept(None, None, None)]
        self.assertEqual(lost, [200, 201, 400, 401])
        self.assertEqual(events.finish()["eventCount"], 4)

    def test_two_bursts_after_startup(self):
        loop = Mock()
        events = VideoEvents("refresh", loop)
        for t, expected in [(5, 0), (26.99, 0), (27, 8), (29, 0), (35, 8), (45, 0)]:
            loop.time.return_value = t
            self.assertFalse(events.intercept(None, b"x", None))
            self.assertEqual(sum(events.intercept(None, bytes(1200), None) for _ in range(15)), expected)
        self.assertEqual(events.finish()["eventBurstMs"], [22000, 30000])
        self.assertEqual(events.finish()["eventLost"], 16)

    def test_single_pending_delay_and_cancel(self):
        sender, loop = Mock(), Mock()
        loop.time.side_effect = [1, 1.038, 2]
        events = VideoEvents("late", loop)
        events.packets = 199
        self.assertTrue(events.intercept(sender, b"A", "fixed"))
        for i in range(100):
            self.assertFalse(events.intercept(sender, b"B", "fixed"))
        sender.sendto.assert_not_called()
        delay, release = loop.call_later.call_args.args
        self.assertEqual(delay, .037)
        release()
        sender.sendto.assert_called_once_with(b"A", "fixed")
        events.packets = 399
        self.assertTrue(events.intercept(sender, b"C", "fixed"))
        report = events.finish()
        loop.call_later.return_value.cancel.assert_called_once()
        self.assertEqual((report["eventCount"], report["eventMeanMs"], report["eventCancelled"]), (1, 38, 1))


if __name__ == "__main__":
    unittest.main()
