namespace RelaxDesk.Rendezvous;

internal sealed record RelayLimits(long BytesPerSecond, long ChannelByteLimit, TimeSpan Idle, TimeSpan PairTimeout,
    int MaxHosts, int MaxSessions, int MaxSessionsPerHost, int MaxPendingChannels)
{
    public RelayUdpOptions? Udp { get; init; }

    public static RelayLimits Read(IConfiguration configuration)
    {
        long rate = configuration.GetValue("Relay:BytesPerSecond", 8L * 1024 * 1024);
        long quota = configuration.GetValue("Relay:ChannelByteLimit", 16L * 1024 * 1024 * 1024);
        int idle = configuration.GetValue("Relay:IdleSeconds", 3600);
        int pair = configuration.GetValue("Relay:PairTimeoutSeconds", 12);
        int hosts = configuration.GetValue("Relay:MaxHosts", 128);
        int sessions = configuration.GetValue("Relay:MaxSessions", 128);
        int perHost = configuration.GetValue("Relay:MaxSessionsPerHost", 4);
        int pending = configuration.GetValue("Relay:MaxPendingChannels", 256);
        if (rate is < 65_536 or > 67_108_864 || quota is < 65_536 or > 1_099_511_627_776 || idle is < 30 or > 86_400 ||
            pair is < 1 or > 12 || hosts is < 1 or > 128 || sessions is < 1 or > 128 || perHost is < 1 or > 4 || pending is < 1 or > 256)
            throw new InvalidOperationException("Invalid relay capacity configuration");
        return new(rate, quota, TimeSpan.FromSeconds(idle), TimeSpan.FromSeconds(pair), hosts, sessions, perHost, pending) { Udp = RelayUdpOptions.Read(configuration) };
    }
}
