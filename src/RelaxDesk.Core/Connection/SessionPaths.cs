using System.Net.Sockets;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Core.Connection;

public enum SessionPath { DirectTcp, DirectQuic, PeerTcp, PeerQuic, Relay, RelayQuic }

public readonly record struct SessionPaths(SessionPath Video, SessionPath Control)
{
    public AddressFamily? VideoFamily { get; init; }
    public AddressFamily? ControlFamily { get; init; }
    public AddressFamilyPreference? Preference { get; init; }

    public string Details(Func<string, string> text) =>
        $"{text("Devices.ConfiguredFamily")} · {text("Devices." + Preference)}\n" +
        $"{text("Devices.VideoPath")} · {Label(Video, text("Viewer.PathDirect"), true)}{Suffix(VideoFamily)}\n" +
        $"{text("Devices.ControlPath")} · {Label(Control, text("Viewer.PathDirect"), true)}{Suffix(ControlFamily)}";

    private static string Suffix(AddressFamily? family) => family switch
    {
        AddressFamily.InterNetwork => " · IPv4",
        AddressFamily.InterNetworkV6 => " · IPv6",
        _ => ""
    };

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
        format(Label(Video, directLabel, includeTransport) + Suffix(VideoFamily), Label(Control, directLabel, includeTransport) + Suffix(ControlFamily));

    public static string Label(SessionPath path, string directLabel, bool includeTransport)
    {
        string label = path switch
        {
            SessionPath.Relay or SessionPath.RelayQuic => "Relay",
            SessionPath.PeerTcp or SessionPath.PeerQuic => "P2P",
            _ => directLabel
        };
        if (!includeTransport) return label;
        return path switch
        {
            SessionPath.Relay => $"{label} (WSS)",
            SessionPath.DirectQuic or SessionPath.PeerQuic or SessionPath.RelayQuic => $"{label} (QUIC)",
            _ => $"{label} (TCP/TLS)"
        };
    }
}
