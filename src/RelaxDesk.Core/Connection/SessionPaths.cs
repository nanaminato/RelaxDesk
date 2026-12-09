using RelaxDesk.Core.Localization;

namespace RelaxDesk.Core.Connection;

public enum SessionPath { DirectTcp, DirectQuic, PeerTcp, PeerQuic, Relay }

public readonly record struct SessionPaths(SessionPath Video, SessionPath Control)
{
    public static SessionPaths FromTransport(bool usesDirectoryRelay, string videoTransport, bool iceVideo,
        bool directTcpVideo, bool quicControl) => usesDirectoryRelay
        ? new(iceVideo && videoTransport == "UDP" ? SessionPath.PeerQuic : directTcpVideo ? SessionPath.PeerTcp : SessionPath.Relay,
            quicControl ? SessionPath.PeerQuic : SessionPath.Relay)
        : new(videoTransport == "UDP" ? SessionPath.DirectQuic : SessionPath.DirectTcp,
            quicControl ? SessionPath.DirectQuic : SessionPath.DirectTcp);

    public string Describe(bool includeTransport = false) =>
        Describe((video, control) => Strings.Format("Viewer.SessionPaths", video, control),
            Strings.Get("Viewer.PathDirect"), includeTransport);

    public string Describe(Func<string, string, string> format, string directLabel, bool includeTransport = false) =>
        format(Label(Video, directLabel, includeTransport), Label(Control, directLabel, includeTransport));

    public static string Label(SessionPath path, string directLabel, bool includeTransport)
    {
        string label = path switch
        {
            SessionPath.Relay => "Relay",
            SessionPath.PeerTcp or SessionPath.PeerQuic => "P2P",
            _ => directLabel
        };
        if (!includeTransport) return label;
        return path switch
        {
            SessionPath.Relay => $"{label} (WSS)",
            SessionPath.DirectQuic or SessionPath.PeerQuic => $"{label} (QUIC)",
            _ => $"{label} (TCP/TLS)"
        };
    }
}
