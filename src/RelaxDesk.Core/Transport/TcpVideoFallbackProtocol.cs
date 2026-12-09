namespace RelaxDesk.Core.Transport;

public static class TcpVideoFallbackProtocol
{
    public const string Capability = "tcp-video-fallback-v2";
    public const string Select = "tcp-video-fallback-select-v2";
    public const string Offer = "tcp-video-fallback-offer-v2";
    public const string Bind = "tcp-video-fallback-bind-v2";
    public const string Ready = "tcp-video-fallback-ready-v2";
    public const string Decision = "tcp-video-fallback-decision-v2";
    public const string KeepAliveCapability = "tcp-video-standby-keepalive-v1";
    public const string KeepAlive = "tcp-video-standby-ping-v1";
    public const string Reason = "direct-tcp-interrupted";
    public static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(4);
}
