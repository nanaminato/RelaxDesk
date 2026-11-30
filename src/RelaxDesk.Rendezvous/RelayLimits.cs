namespace RelaxDesk.Rendezvous;

internal sealed record RelayLimits(long BytesPerSecond, long ChannelByteLimit, TimeSpan Idle)
{
    public static RelayLimits Read(IConfiguration configuration)
    {
        long rate = configuration.GetValue("Relay:BytesPerSecond", 8L * 1024 * 1024);
        long quota = configuration.GetValue("Relay:ChannelByteLimit", 16L * 1024 * 1024 * 1024);
        int idle = configuration.GetValue("Relay:IdleSeconds", 3600);
        if (rate is < 65_536 or > 67_108_864 || quota is < 65_536 or > 1_099_511_627_776 || idle is < 30 or > 86_400)
            throw new InvalidOperationException("Invalid relay capacity configuration");
        return new(rate, quota, TimeSpan.FromSeconds(idle));
    }
}
