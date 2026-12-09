using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

internal sealed record ComputerEdit(SavedComputer Device, string Password, bool Remember, bool Connect, string? TrustReset)
{
    public override string ToString() => "ComputerEdit [credentials redacted]";
}
