using RelaxDesk.Core.Connection;
using System.Net.Sockets;
using System.Diagnostics;
using System.Net;
using System.Text;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

public sealed record IceRemoteCandidate(AddressFamily Family, string Type)
{
    public string Diagnostic => $"remote_family={(Family == AddressFamily.InterNetworkV6 ? "v6" : "v4")} remote_type={Type}";
}

public interface IIceVideoPath : IDisposable
{
    AddressFamilyPreference Preference => AddressFamilyPreference.PreferIPv6;
    IceRemoteCandidate? SelectedRemote => null;
    IPEndPoint LocalProxy { get; }
    Task<string?> Gather(CancellationToken cancellation);
    Task<bool> Nominate(string description, CancellationToken cancellation);
}

internal readonly record struct IceCandidateSnapshot(string? Description, bool Complete);

internal interface IIceCandidateRefresh
{
    Task<IceCandidateSnapshot> GatherInitial(CancellationToken cancellation);
    Task<string?> Refresh(CancellationToken cancellation);
}

public static class IceVideoProtocol
{
    public const string DescriptionKind = "ice-video-description-v1";
    public const string RefreshCapability = "ice-refresh-v2";
    private const string InitialKind = "ice-video-initial-v2";
    private const string RefreshKind = "ice-video-refresh-v2";
    private const int DescriptionLimit = 4096;
    private const int CandidateLimit = 24;
    internal const int NativeDescriptionBufferSize = 16 * 1024;
    private const string EndOfCandidates = "a=end-of-candidates\r\n";
    public static readonly TimeSpan GatherLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RefreshLimit = TimeSpan.FromMilliseconds(350);
    public static readonly TimeSpan NominationLimit = TimeSpan.FromSeconds(3);

    public static Task<bool> Exchange(Stream authenticatedControl, IIceVideoPath path, CancellationToken cancellation,
        Action<string>? diagnostic = null, bool refresh = false) =>
        ExchangeCore(authenticatedControl, path, cancellation, diagnostic, refresh, allowLoopback: false);

    internal static Task<bool> ExchangeLoopbackProbe(Stream authenticatedControl, IIceVideoPath path, CancellationToken cancellation) =>
        ExchangeCore(authenticatedControl, path, cancellation, null, refresh: true, allowLoopback: true);

    private static async Task<bool> ExchangeCore(Stream authenticatedControl, IIceVideoPath path, CancellationToken cancellation,
        Action<string>? diagnostic, bool refresh, bool allowLoopback)
    {
        string? description;
        var refreshable = refresh ? path as IIceCandidateRefresh ??
            throw new InvalidOperationException("ICE candidate refresh is unavailable") : null;
        bool incomplete = false;
        bool timedOut = false;
        long started = Stopwatch.GetTimestamp();
        using (var gather = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            gather.CancelAfter(GatherLimit);
            try
            {
                if (refreshable is null) description = await path.Gather(gather.Token);
                else
                {
                    var snapshot = await refreshable.GatherInitial(gather.Token);
                    description = snapshot.Description;
                    incomplete = !snapshot.Complete;
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                timedOut = true;
                description = null;
            }
        }
        long initialGatherMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        description = FilterDescription(description, NativeDescriptionBufferSize, path.Preference, allowLoopback);
        await Wire.Write(authenticatedControl, new(refresh ? InitialKind : DescriptionKind,
            Text: description, Width: incomplete ? 1 : 0), cancellation);
        var remote = await Wire.Read(authenticatedControl, cancellation, 8 * 1024);
        if (remote != new Packet(refresh ? InitialKind : DescriptionKind, Text: remote.Text, Width: remote.Width) ||
            remote.Width is not (0 or 1) || !refresh && remote.Width != 0)
            throw new InvalidDataException("Invalid ICE video description packet");
        string? filtered = ValidateRemote(remote.Text, path.Preference, allowLoopback);
        if (refresh && (incomplete || remote.Width == 1))
        {
            string? update = null;
            if (incomplete)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                var remaining = GatherLimit - Stopwatch.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero)
                {
                    budget.CancelAfter(remaining < RefreshLimit ? remaining : RefreshLimit);
                    try
                    {
                        update = FilterDescription(await refreshable!.Refresh(budget.Token), NativeDescriptionBufferSize,
                            path.Preference, allowLoopback);
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { timedOut = true; }
                }
                else timedOut = true;
            }
            await Wire.Write(authenticatedControl, new(RefreshKind, Text: update), cancellation);
            var remoteUpdate = await Wire.Read(authenticatedControl, cancellation, 8 * 1024);
            if (remoteUpdate != new Packet(RefreshKind, Text: remoteUpdate.Text) ||
                remote.Width == 0 && remoteUpdate.Text is not null)
                throw new InvalidDataException("Invalid ICE candidate refresh packet");
            string? filteredUpdate = ValidateRemote(remoteUpdate.Text, path.Preference, allowLoopback);
            description = UpdateDescription(description, update);
            filtered = UpdateDescription(filtered, filteredUpdate);
        }
        if (diagnostic is not null)
            diagnostic($"ice_gather {DescribeGather(description, timedOut)} initial_ms={initialGatherMs}");
        if (description is null || filtered is null)
        {
            diagnostic?.Invoke($"ice_nomination result=skipped local_ready={description is not null} remote_ready={filtered is not null}");
            return false;
        }

        using var nominate = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        nominate.CancelAfter(NominationLimit);
        started = Stopwatch.GetTimestamp();
        try
        {
            bool nominated = await path.Nominate(filtered, nominate.Token);
            diagnostic?.Invoke($"ice_nomination result={(nominated ? "nominated" : "failed")} elapsed_ms={(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
            if (nominated) diagnostic?.Invoke("ice_selected " + (path.SelectedRemote?.Diagnostic ?? "remote_family=unknown remote_type=unknown"));
            return nominated;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            diagnostic?.Invoke($"ice_nomination result=timeout elapsed_ms={(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
            return false;
        }
    }

    private static string? UpdateDescription(string? initial, string? update)
    {
        if (update is null) return initial;
        if (initial is null) return update;
        if (!initial.Split("\r\n").Take(2).SequenceEqual(update.Split("\r\n").Take(2), StringComparer.Ordinal))
            throw new InvalidDataException("ICE credentials changed during candidate refresh");
        return update;
    }

    public static string? FilterDescription(string? value) => FilterDescription(value, DescriptionLimit);

    internal static string? FilterLocalDescription(string? value, AddressFamilyPreference preference = default) =>
        FilterDescription(value, NativeDescriptionBufferSize, preference);

    internal static string? FilterLoopbackProbe(string? value) =>
        FilterDescription(value, NativeDescriptionBufferSize, allowLoopback: true);

    public static string? ValidateRemote(string? value, AddressFamilyPreference preference) =>
        ValidateRemote(value, preference, allowLoopback: false);

    private static string? ValidateRemote(string? value, AddressFamilyPreference preference, bool allowLoopback)
    {
        if (value is null) return null;
        if (FilterDescription(value, DescriptionLimit, allowLoopback: allowLoopback) is null)
            throw new InvalidDataException("Invalid ICE description");
        return FilterDescription(value, DescriptionLimit, preference, allowLoopback);
    }

    internal static IceRemoteCandidate? ParseSelected(string line)
    {
        var fields = line.TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 8 || fields[7] is not ("host" or "srflx" or "prflx" or "relay")) return null;
        string type = fields[7];
        fields[7] = "host";
        var candidate = NormalizeCandidate(string.Join(' ', fields));
        return candidate is null ? null : new(candidate.Address.AddressFamily, type);
    }

    public static async Task<string?> GatherRecoveryDescription(IIceVideoPath path, CancellationToken cancellation,
        Action<string>? diagnostic = null)
    {
        long started = Stopwatch.GetTimestamp();
        string? description = null;
        bool timedOut = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(GatherLimit);
        try
        {
            if (path is not IIceCandidateRefresh refreshable)
                description = FilterLocalDescription(await path.Gather(budget.Token), path.Preference);
            else
            {
                var snapshot = await refreshable.GatherInitial(budget.Token);
                description = FilterLocalDescription(snapshot.Description, path.Preference);
                if (!snapshot.Complete)
                {
                    // Keep the original host candidates if a late STUN reply misses the deadline.
                    using var refresh = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    refresh.CancelAfter(RefreshLimit);
                    description = UpdateDescription(description,
                        FilterLocalDescription(await refreshable.Refresh(refresh.Token), path.Preference));
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { timedOut = true; }
        if (diagnostic is not null)
            diagnostic($"ice_gather {DescribeGather(description, timedOut)} elapsed_ms={(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
        return description;
    }

    private static string DescribeGather(string? description, bool timedOut)
    {
        var candidates = description?.Split("\r\n").Where(line => line.StartsWith("a=candidate:", StringComparison.Ordinal)).ToArray() ?? [];
        int reflected = candidates.Count(line => line.EndsWith(" typ srflx", StringComparison.Ordinal));
        int ipv6 = candidates.Count(line => line.Split(' ')[4].Contains(':'));
        return $"result={(timedOut ? "timeout" : description is null ? "no-usable-description" : "ready")} host={candidates.Length - reflected} srflx={reflected} ipv4={candidates.Length - ipv6} ipv6={ipv6}";
    }

    private static string? FilterDescription(string? value, int inputLimit, AddressFamilyPreference preference = default,
        bool allowLoopback = false)
    {
        if (value is not { Length: > 0 } || value.Length >= inputLimit ||
            value.Any(c => !char.IsAscii(c) || char.IsControl(c) && c is not ('\r' or '\n')))
            return null;
        var lines = value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? user = Credential("a=ice-ufrag:", 4), password = Credential("a=ice-pwd:", 22);
        if (user is null || password is null) return null;
        var groups = lines.Select(NormalizeCandidate).OfType<Candidate>()
            .Where(candidate => (allowLoopback || !IPAddress.IsLoopback(candidate.Address)) && preference.Allows(candidate.Address))
            .OrderByDescending(candidate => candidate.Priority)
            .DistinctBy(candidate => (candidate.Address, candidate.Port))
            .GroupBy(candidate => (candidate.Address.AddressFamily, candidate.Reflected))
            .Select(group => group.Take(CandidateLimit).ToArray()).ToArray();
        var result = new StringBuilder().Append(user).Append("\r\n").Append(password).Append("\r\n");
        int accepted = 0;
        for (int index = 0; index < CandidateLimit && accepted < CandidateLimit; index++)
        {
            foreach (var group in groups)
            {
                if (index >= group.Length) continue;
                var line = group[index].Description;
                if (result.Length + line.Length + 2 + EndOfCandidates.Length >= DescriptionLimit) continue;
                result.Append(line).Append("\r\n");
                if (++accepted == CandidateLimit) break;
            }
        }
        return accepted == 0 ? null : result.Append(EndOfCandidates).ToString();

        string? Credential(string prefix, int minimum)
        {
            var fields = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Take(2).ToArray();
            return fields.Length == 1 && fields[0].Length >= prefix.Length + minimum && fields[0].Length <= prefix.Length + 256 &&
                fields[0][prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') ? fields[0] : null;
        }
    }

    private sealed record Candidate(IPAddress Address, ushort Port, uint Priority, bool Reflected, string Description);

    private static Candidate? NormalizeCandidate(string line)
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
        if (!DirectTcpCandidates.Usable(address) || fields[7] == "srflx" && IPAddress.IsLoopback(address)) return null;
        string normalized = FormattableString.Invariant($"{fields[0]} 1 UDP {priority} {address} {port} typ {fields[7]}");
        return new(address, port, priority, fields[7] == "srflx", normalized);
    }
}
