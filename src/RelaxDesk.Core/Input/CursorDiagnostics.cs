using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core.Input;

public static class CursorDiagnostics
{
    // The binding ticket is fresh, random and never logged. Domain separation keeps
    // the diagnostic identifier distinct from credentials and attachment proofs.
    public static string SessionId(string bindingTicket) => Fingerprint(
        Encoding.ASCII.GetBytes("RelaxDesk cursor diagnostics v1:" + bindingTicket));

    public static string Describe(RemotePointerUpdate update)
    {
        string shape = update.Data is { Length: > 0 } data ? Fingerprint(data) : "none";
        return $"display_generation={update.DisplayGeneration} mode={update.Mode} type={update.PointerType} width={update.Width} height={update.Height} pitch={update.Pitch} hotspot_x={update.HotspotX} hotspot_y={update.HotspotY} compressed={update.Compressed} shape_bytes={update.Data?.Length ?? 0} shape_id={shape}";
    }

    private static string Fingerprint(ReadOnlySpan<byte> input) => Convert.ToHexString(SHA256.HashData(input).AsSpan(0, 16));
}
