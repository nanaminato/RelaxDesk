using System.Diagnostics;
using System.Globalization;
using System.Text;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Diagnostics;

public static class PacketLossDisplay
{
    public static string Format(QuicSendStatistics? sample, Func<string, string> localize)
    {
        double? percent = sample?.EstimatedLossPercent();
        string suffix = percent.HasValue ? "" : $" ({localize("Network.NoSample")})";
        return $"{localize("Network.PacketLoss")} {percent.GetValueOrDefault():F2}%{suffix}";
    }
}

public enum NetworkHealthTone
{
    Unknown,
    Optimal,
    Good,
    Degraded
}

public readonly record struct NetworkDiagnosticEvent(long ElapsedMs, string Category, string Stage, string Detail);

public sealed record NetworkDiagnosticSnapshot(
    ConnectionPathPreference? PathPreference,
    NetworkMode? RequestedNetwork,
    AddressFamilyPreference? AddressPreference,
    bool Reconnect,
    SessionPaths? CurrentPaths,
    SessionPaths? ConfirmedPaths,
    string? ControlSelectionReason,
    string? FallbackReason,
    bool DirectRecoveryApproved,
    bool IceRecoveryApproved,
    bool RelayRecoveryApproved,
    bool ControlRecoveryApproved,
    int ProbeCount,
    int QueryCount,
    int RecoveryAttempts,
    int IceEventCount,
    IReadOnlyList<NetworkDiagnosticEvent> Events)
{
    public NetworkHealthTone EvaluateTone(double controlRttMs, VideoNetworkStatistics? network)
    {
        if (ConfirmedPaths is not { } confirmed) return NetworkHealthTone.Unknown;

        double lossPercent = network?.HostSend?.EstimatedLossPercent() ?? 0;
        double gapPercent = 0;
        if (network is { } udp)
        {
            double observed = udp.Frames.DeliveredFrames + (double)udp.Frames.MissingFrames;
            if (observed > 0) gapPercent = udp.Frames.MissingFrames * 100d / observed;
        }

        if (!string.IsNullOrEmpty(FallbackReason) ||
            confirmed.Video == SessionPath.Relay ||
            (double.IsFinite(controlRttMs) && controlRttMs > 150d) ||
            lossPercent > 3d || gapPercent > 5d)
            return NetworkHealthTone.Degraded;

        if (confirmed.Video is SessionPath.DirectQuic or SessionPath.PeerQuic &&
            (!double.IsFinite(controlRttMs) || controlRttMs < 0 || controlRttMs <= 60d) &&
            lossPercent <= 1d)
            return NetworkHealthTone.Optimal;

        return NetworkHealthTone.Good;
    }

    public string FormatTimeline()
    {
        if (Events.Count == 0) return "";
        var builder = new StringBuilder(Events.Count * 56);
        foreach (var item in Events)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(CultureInfo.InvariantCulture, $"+{item.ElapsedMs,5} ms  [{item.Category}] {item.Stage}");
            if (item.Detail.Length > 0)
            {
                builder.Append(' ');
                builder.Append(item.Detail);
            }
        }
        return builder.ToString();
    }
}

public sealed class NetworkDiagnosticRecorder
{
    public const int MaxEvents = 64;

    private readonly Lock _sync = new();
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly Queue<NetworkDiagnosticEvent> _events = new(MaxEvents);

    private ConnectionPathPreference? _pathPreference;
    private NetworkMode? _requestedNetwork;
    private AddressFamilyPreference? _addressPreference;
    private bool _reconnect;
    private string? _controlSelectionReason;
    private bool _directRecoveryApproved;
    private bool _iceRecoveryApproved;
    private bool _relayRecoveryApproved;
    private bool _controlRecoveryApproved;
    private int _probeCount;
    private int _queryCount;
    private int _recoveryAttempts;
    private int _iceEventCount;

    public void RecordConnectionStep(string step)
    {
        if (string.IsNullOrWhiteSpace(step)) return;
        long fallbackElapsed = (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;

        lock (_sync)
        {
            if (step.StartsWith("route ", StringComparison.Ordinal))
            {
                ParseRouteStepLocked(step, fallbackElapsed);
                return;
            }

            if (step.EndsWith("-tcp", StringComparison.Ordinal) ||
                step.EndsWith("-tls", StringComparison.Ordinal) ||
                step.EndsWith("-quic", StringComparison.Ordinal))
            {
                AppendLocked(new NetworkDiagnosticEvent(fallbackElapsed, "Transport", step, ""));
            }
        }
    }

    public void RecordIceDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        long elapsed = (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        lock (_sync)
        {
            _iceEventCount++;
            int space = message.IndexOf(' ');
            string stage = space > 0 ? message[..space] : message;
            string detail = space > 0 ? message[(space + 1)..].Trim() : "";
            AppendLocked(new NetworkDiagnosticEvent(elapsed, "ICE", stage, detail));
        }
    }

    public NetworkDiagnosticSnapshot Snapshot(SessionPaths? currentPaths, SessionPaths? confirmedPaths, string? fallbackReason)
    {
        lock (_sync)
        {
            return new NetworkDiagnosticSnapshot(
                _pathPreference,
                _requestedNetwork,
                _addressPreference,
                _reconnect,
                currentPaths,
                confirmedPaths,
                _controlSelectionReason,
                fallbackReason,
                _directRecoveryApproved,
                _iceRecoveryApproved,
                _relayRecoveryApproved,
                _controlRecoveryApproved,
                _probeCount,
                _queryCount,
                _recoveryAttempts,
                _iceEventCount,
                _events.ToArray());
        }
    }

    private void ParseRouteStepLocked(string step, long fallbackElapsed)
    {
        // Format: "route ms=<N> <stage> [key=value ...]"
        string[] parts = step.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return;

        long elapsed = fallbackElapsed;
        int stageIndex = 1;
        if (parts[1].StartsWith("ms=", StringComparison.Ordinal) &&
            long.TryParse(parts[1].AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMs))
        {
            elapsed = parsedMs;
            stageIndex = 2;
        }
        if (stageIndex >= parts.Length) return;

        string stage = parts[stageIndex];
        string detail = stageIndex + 1 < parts.Length
            ? string.Join(' ', parts, stageIndex + 1, parts.Length - stageIndex - 1)
            : "";

        string category = stage switch
        {
            "probe" or "candidates" or "direct" => "Probe",
            "query" => "Query",
            "relay" => "Relay",
            "recovery_offer" or "recovery_approval" or "recovery_offer_received" or "recovery_staged" => "Recovery",
            "confirmed" => "Path",
            _ => "Route"
        };

        switch (stage)
        {
            case "start":
                if (TryReadBool(parts, stageIndex + 1, "reconnect", out bool reconnect)) _reconnect = reconnect;
                if (TryReadEnum(parts, stageIndex + 1, "preference", out ConnectionPathPreference pref)) _pathPreference = pref;
                if (TryReadEnum(parts, stageIndex + 1, "network", out NetworkMode net)) _requestedNetwork = net;
                if (TryReadEnum(parts, stageIndex + 1, "family", out AddressFamilyPreference fam)) _addressPreference = fam;
                break;
            case "probe":
                if (TryReadValue(parts, stageIndex + 1, "state", out string? probeState) && probeState == "started")
                    _probeCount++;
                break;
            case "query":
                if (TryReadValue(parts, stageIndex + 1, "state", out string? queryState) && queryState == "started")
                    _queryCount++;
                break;
            case "selected":
                if (TryReadValue(parts, stageIndex + 1, "reason", out string? reason))
                    _controlSelectionReason = reason;
                break;
            case "recovery_approval":
                if (TryReadBool(parts, stageIndex + 1, "direct", out bool direct)) _directRecoveryApproved = direct;
                if (TryReadBool(parts, stageIndex + 1, "ice", out bool ice)) _iceRecoveryApproved = ice;
                if (TryReadBool(parts, stageIndex + 1, "relay", out bool relay)) _relayRecoveryApproved = relay;
                if (TryReadBool(parts, stageIndex + 1, "control", out bool control)) _controlRecoveryApproved = control;
                break;
            case "recovery_offer_received":
                _recoveryAttempts++;
                break;
        }

        AppendLocked(new NetworkDiagnosticEvent(elapsed, category, stage, detail));
    }

    private void AppendLocked(NetworkDiagnosticEvent item)
    {
        if (_events.Count >= MaxEvents) _events.Dequeue();
        _events.Enqueue(item);
    }

    private static bool TryReadValue(string[] parts, int startIndex, string key, out string? value)
    {
        string prefix = key + "=";
        for (int i = startIndex; i < parts.Length; i++)
        {
            if (parts[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                value = parts[i][prefix.Length..];
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryReadBool(string[] parts, int startIndex, string key, out bool value)
    {
        if (TryReadValue(parts, startIndex, key, out string? raw) && bool.TryParse(raw, out value))
            return true;
        value = false;
        return false;
    }

    private static bool TryReadEnum<TEnum>(string[] parts, int startIndex, string key, out TEnum value)
        where TEnum : struct, Enum
    {
        if (TryReadValue(parts, startIndex, key, out string? raw) && Enum.TryParse(raw, ignoreCase: true, out value))
            return true;
        value = default;
        return false;
    }
}
