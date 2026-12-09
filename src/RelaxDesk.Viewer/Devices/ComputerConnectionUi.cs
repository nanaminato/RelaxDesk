using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

internal sealed record ComputerEdit(SavedComputer Device, string Password, bool Remember, bool Connect, string? TrustReset)
{
    public override string ToString() => "ComputerEdit [credentials redacted]";
}
