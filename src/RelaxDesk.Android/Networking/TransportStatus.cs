using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

internal static class TransportStatus
{
    public static string? VideoReason(SessionPath path, NetworkMode preference, NetworkMode active, string? fallback)
    {
        if (path is SessionPath.DirectQuic or SessionPath.PeerQuic or SessionPath.RelayQuic) return null;
        if (preference == NetworkMode.Tcp) return "video_transport_tcp";
        if (active == NetworkMode.Tcp && fallback is null or "udp-local-unavailable") return "Transport.ReconnectTcp";
        return fallback switch
        {
            null => null,
            "udp-local-unavailable" => "Transport.Text517",
            "udp-not-offered" => "Transport.Text510",
            "udp-attach-failed" => "Transport.Text514",
            "udp-datagrams-silent" => "Transport.Text513",
            "udp-interrupted" => "Transport.Text512",
            "udp-host-fallback" => "Transport.Text511",
            "udp-persistent-loss" or "udp-recovered-persistent-loss" => "Transport.Text516",
            "udp-frame-too-large" => "Transport.Text519",
            TcpVideoFallbackProtocol.Reason => "Transport.DirectTcpFallback",
            "udp-host-send-interrupted" => "Transport.Text509",
            _ => "Transport.Text515"
        };
    }

    public static string? AudioReason(SystemAudioQuality quality, bool packaged, bool opus, bool quic, long attempt)
    {
        if (!opus) return quality == SystemAudioQuality.Lossless ? "Transport.Lossless" :
            packaged ? "Transport.NoOpus" : "Transport.NoLocalOpus";
        if (quic) return null;
        return attempt > 0 ? "Transport.AudioRecovery" : "Transport.NoQuicAudio";
    }
}
