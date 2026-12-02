namespace RelaxDesk.Core;

public static class HostStatusProtocol
{
    public static readonly Packet Request = new("host-status-v1");
    public static readonly Packet Response = new("host-reachable-v1");
}
