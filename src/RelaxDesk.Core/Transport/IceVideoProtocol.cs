using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core;

public interface IIceVideoPath : IDisposable
{
    IPEndPoint LocalProxy { get; }
    Task<string?> Gather(CancellationToken cancellation);
    Task<bool> Nominate(string description, CancellationToken cancellation);
}

public static class IceVideoProtocol
{
    public const string DescriptionKind = "ice-video-description-v1";
    public static readonly TimeSpan GatherLimit = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan NominationLimit = TimeSpan.FromSeconds(3);

    public static async Task<bool> Exchange(Stream authenticatedControl, IIceVideoPath path, CancellationToken cancellation)
    {
        string? description;
        using (var gather = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            gather.CancelAfter(GatherLimit);
            try { description = await path.Gather(gather.Token); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { description = null; }
        }
        description = FilterDescription(description);
        await Wire.Write(authenticatedControl, new Packet(DescriptionKind, Text: description), cancellation);
        var remote = await Wire.Read(authenticatedControl, cancellation, 8 * 1024);
        if (remote != new Packet(DescriptionKind, Text: remote.Text))
            throw new InvalidDataException("Invalid ICE video description packet");
        string? filtered = FilterDescription(remote.Text);
        if (description is null || filtered is null) return false;

        using var nominate = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        nominate.CancelAfter(NominationLimit);
        try { return await path.Nominate(filtered, nominate.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    public static string? FilterDescription(string? value)
    {
        if (value is not { Length: > 0 and < 4096 } || value.Any(c => !char.IsAscii(c) || char.IsControl(c) && c is not ('\r' or '\n')))
            return null;
        var lines = value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? user = Credential("a=ice-ufrag:", 4), password = Credential("a=ice-pwd:", 22);
        if (user is null || password is null) return null;
        var candidates = lines.Select(NormalizeCandidate).OfType<string>().Distinct(StringComparer.Ordinal).Take(24).ToArray();
        return candidates.Length == 0 ? null : string.Join("\r\n", new[] { user, password }.Concat(candidates).Append("a=end-of-candidates")) + "\r\n";

        string? Credential(string prefix, int minimum)
        {
            var fields = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Take(2).ToArray();
            return fields.Length == 1 && fields[0].Length >= prefix.Length + minimum && fields[0].Length <= prefix.Length + 256 &&
                fields[0][prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') ? fields[0] : null;
        }
    }

    static string? NormalizeCandidate(string line)
    {
        const string prefix = "a=candidate:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || line.Length >= 256) return null;
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 8 || fields[0].Length <= prefix.Length || fields[0].Length > prefix.Length + 31 ||
            !fields[0][prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') ||
            fields[1] != "1" || !fields[2].Equals("UDP", StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(fields[3], out uint priority) || !IPAddress.TryParse(fields[4], out var address) ||
            !ushort.TryParse(fields[5], out ushort port) || port == 0 || fields[6] != "typ" || fields[7] is not ("host" or "srflx"))
            return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.Any.Equals(address) || IPAddress.IPv6Any.Equals(address) || IPAddress.Broadcast.Equals(address) ||
            address.IsIPv6Multicast || address.IsIPv6LinkLocal ||
            (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224)) return null;
        return FormattableString.Invariant($"{fields[0]} 1 UDP {priority} {address} {port} typ {fields[7]}");
    }
}
