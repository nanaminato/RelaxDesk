using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile;
using static RelaxDesk.Core.Connection.VideoStallAction;

internal static class AndroidVideoRecoveryChecks
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidDataException("Android video recovery: " + label);
            checks++;
        }

        AndroidVideoRecovery Start()
        {
            var recovery = new AndroidVideoRecovery();
            recovery.SetSurface(true);
            recovery.Presented();
            recovery.Poll(0, 1, false, false);
            recovery.Input();
            return recovery;
        }

        var view = Start();
        Check(view.CanSendInput, "first presentation");
        Check(view.Poll(499, 11, false, false) == None, "no early ping");
        Check(view.Poll(500, 12, false, false) == Probe, "queue ping");
        Check(!view.Reply(3, 510, false), "unrelated remapped ping");
        Check(view.Reply(12, 530, false), "wire pong resolved to queued probe");
        Check(view.Poll(750, 13, false, false) == Healthy, "static desktop");
        Check(view.Poll(40000, 14, false, false) == None, "no idle refresh");

        foreach (int gap in new[] { 500, 1000, 3000, 5000, 10000 })
        {
            var outage = Start();
            bool retried = false;
            int refreshes = 0;
            for (int t = 250; t < gap; t += 250)
            {
                var action = outage.Poll(t, t, false, false);
                if (action == Refresh) refreshes++;
                if (action == Reconnect) { retried = true; Check(t == 5500, "dual silence deadline"); break; }
            }
            Check(retried == (gap == 10000), "retry decision " + gap);
            Check(refreshes == (gap >= 3000 ? 1 : 0), "bounded refresh " + gap);
            Check(!outage.TakeDecoderReset(), "no codec reset on link silence");
            if (!retried)
            {
                outage.Received();
                outage.Presented();
                Check(outage.Poll(gap, 45, false, false) == (gap == 500 ? None : Resumed), "presentation ends stall");
            }
        }

        foreach (bool rgb in new[] { false, true })
        {
            var blocked = Start();
            blocked.Poll(500, 99, false, rgb);
            blocked.Received();
            Check(blocked.Poll(750, 100, false, rgb) == Refresh, "try IDR before reset");
            blocked.Received(); blocked.Received();
            Check(!blocked.TakeDecoderReset(), "wait for keyframe");
            blocked.Poll(1750, 101, false, rgb);
            Check(blocked.TakeDecoderReset() == !rgb && !blocked.TakeDecoderReset(), "only reset MediaCodec once");
        }

        var pause = Start();
        pause.Poll(500, 9, false, false);
        pause.SetSurface(false);
        Check(!pause.CanSendInput && !pause.Reply(9, 501, false), "detach cancels probe and gates input");
        Check(pause.Poll(9000, 10, false, false) == None, "no background timeout");
        pause.SetSurface(true);
        Check(!pause.CanSendInput, "surface requires new frame");
        pause.Presented();
        Check(pause.CanSendInput && pause.Poll(10000, 11, false, false) == None, "resume");
        pause.Input();
        Check(pause.Poll(11000, 12, true, false) == None, "route change takes priority");
        var slow = Start();
        slow.Poll(500, 7, false, false);
        Check(slow.Poll(1250, 8, false, false) == Refresh, "slow probe");
        Check(slow.Reply(7, 1600, false) && slow.Poll(1750, 9, false, false) == SlowReply, "delayed pong");
        Check(slow.Poll(2000, 10, false, false) == None, "no duplicate reduction");
        Check(AndroidVideoRecovery.SelectNetwork(NetworkMode.Auto, false) == NetworkMode.Auto, "default auto");
        Check(AndroidVideoRecovery.SelectNetwork(NetworkMode.Auto, true) == NetworkMode.Tcp, "temporary fallback");
        foreach (var mode in new[] { NetworkMode.Udp, NetworkMode.Tcp })
            Check(AndroidVideoRecovery.SelectNetwork(mode, true) == mode, "preserve explicit transport");

        var behind = Start();
        behind.ObserveFrame(17);
        Check(behind.Poll(500, 62, false, false) == Probe, "progress sample requested");
        Check(behind.Reply(62, 520, false, 18), "Host has written a newer frame");
        Check(behind.Poll(750, 63, false, false) == Refresh, "refresh before replacing TCP");
        Check(behind.Poll(2499, 64, false, false) == None, "allow in-flight delivery");
        Check(behind.Poll(2500, 65, false, false) == Rebind, "replace stalled video only");
        var current = Start();
        current.ObserveFrame(20);
        current.Poll(500, 66, false, false);
        Check(current.Reply(66, 530, false, 19) && current.Poll(750, 67, false, false) == Healthy,
            "late progress sample must not replace a working path");
        const NetworkMode auto = NetworkMode.Auto, tcp = NetworkMode.Tcp;
        const SystemAudioQuality automatic = SystemAudioQuality.Automatic;
        Check(TransportStatus.VideoReason(SessionPath.DirectTcp, tcp, tcp, null) == "video_transport_tcp", "forced TCP");
        Check(TransportStatus.VideoReason(SessionPath.DirectTcp, auto, tcp, "udp-local-unavailable") == "Transport.ReconnectTcp", "temporary TCP");
        Check(TransportStatus.VideoReason(SessionPath.DirectTcp, auto, auto, "udp-persistent-loss") == "Transport.Text516", "UDP loss");
        Check(TransportStatus.VideoReason(SessionPath.RelayQuic, auto, auto, "udp-interrupted") is null &&
            SessionPaths.Label(SessionPath.RelayQuic, "Direct", true) == "Relay (QUIC)", "QUIC Relay status");
        Check(TransportStatus.VideoReason(SessionPath.PeerQuic, auto, auto, "udp-interrupted") is null, "clear stale fallback");
        Check(TransportStatus.AudioReason(automatic, false, false, false, 0) == "Transport.NoLocalOpus", "missing Opus");
        Check(TransportStatus.AudioReason(SystemAudioQuality.Lossless, false, false, false, 0) == "Transport.Lossless", "PCM by choice");
        Check(TransportStatus.AudioReason(automatic, true, false, false, 0) == "Transport.NoOpus", "Opus not negotiated");
        Check(TransportStatus.AudioReason(automatic, true, true, false, 1) == "Transport.AudioRecovery", "audio downgrade");
        Check(TransportStatus.AudioReason(automatic, true, true, true, 2) is null, "audio upgraded");
        return checks;
    }
}
