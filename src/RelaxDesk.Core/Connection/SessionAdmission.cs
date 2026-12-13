using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RelaxDesk.Core.Connection;

public sealed class AdmissionRateLimits(TimeProvider? clock = null)
{
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<(string Scope, string Key), (long Start, int Count)> _counters = new();
    private readonly Dictionary<string, (long Window, long Last, int Count)> _failures = new(StringComparer.Ordinal);
    private const int Capacity = 2048;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static string AddressKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork) return address.ToString();
        return Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8));
    }

    public bool Take(string scope, string key, int limit)
    {
        lock (_sync)
        {
            long now = _time.GetTimestamp();
            var id = (scope, key);
            if (_counters.TryGetValue(id, out var current) && _time.GetElapsedTime(current.Start, now) < Window)
            {
                if (current.Count >= limit) return false;
                _counters[id] = (current.Start, current.Count + 1);
                return true;
            }
            if (_counters.Count >= Capacity && !_counters.ContainsKey(id))
            {
                foreach (var stale in _counters.Where(x => _time.GetElapsedTime(x.Value.Start, now) >= Window).ToArray())
                    _counters.Remove(stale.Key);
                if (_counters.Count >= Capacity) return false;
            }
            _counters[id] = (now, 1);
            return true;
        }
    }

    public bool CanVerifyPassword(string key)
    {
        lock (_sync)
        {
            long now = _time.GetTimestamp();
            if (!_failures.TryGetValue(key, out var value) || _time.GetElapsedTime(value.Window, now) >= Window) return true;
            int seconds = value.Count < 3 ? 0 : 1 << Math.Min(value.Count - 2, 4);
            return _time.GetElapsedTime(value.Last, now) >= TimeSpan.FromSeconds(seconds);
        }
    }

    public void PasswordFailed(string key)
    {
        lock (_sync)
        {
            long now = _time.GetTimestamp();
            if (!_failures.TryGetValue(key, out var current) && _failures.Count == Capacity)
            {
                foreach (var stale in _failures.Where(x => _time.GetElapsedTime(x.Value.Window, now) >= Window).ToArray())
                    _failures.Remove(stale.Key);
                if (_failures.Count == Capacity) return; // hard attempt quotas still apply
            }
            if (current.Count == 0 || _time.GetElapsedTime(current.Window, now) >= Window)
                _failures[key] = (now, now, 1);
            else _failures[key] = (current.Window, now, Math.Min(6, current.Count + 1));
        }
    }

    public void ClearPasswordFailures(string key)
    {
        lock (_sync) _failures.Remove(key);
    }

}

// This credential proves prior issuance; callers still verify a fresh device proof,
// the password, and current local trust. It is not a bearer access token.
public static class DeviceAdmissionCredential
{
    public static string Issue(X509Certificate2 host, string fingerprint, DateTimeOffset now)
    {
        long expires = now.AddDays(30).ToUnixTimeSeconds();
        using var key = host.GetRSAPrivateKey() ?? throw new CryptographicException("Device issuer unavailable");
        byte[] signature = key.SignData(Payload(fingerprint, expires), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return FormattableString.Invariant($"{expires}.{Convert.ToBase64String(signature)}");
    }

    public static bool Verify(X509Certificate2 host, string fingerprint, string value, DateTimeOffset now)
    {
        if (value.Length is < 16 or > 800 || value.IndexOf('.') is not (> 0 and < 16)) return false;
        int separator = value.IndexOf('.');
        if (!long.TryParse(value.AsSpan(0, separator), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out long expires) ||
            expires <= now.ToUnixTimeSeconds() || expires > now.AddDays(30).ToUnixTimeSeconds()) return false;
        Span<byte> signature = stackalloc byte[512];
        if (!Convert.TryFromBase64Chars(value.AsSpan(separator + 1), signature, out int count)) return false;
        using var key = host.GetRSAPublicKey();
        return key is not null && count == (key.KeySize + 7) / 8 &&
            key.VerifyData(Payload(fingerprint, expires), signature[..count], HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    private static byte[] Payload(string fingerprint, long expires) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"RelaxDesk device-admission v1\n{fingerprint}\n{expires}"));
}

public sealed class SingleSessionAdmission
{
    public sealed class Lease
    {
        internal Lease(string? deviceFingerprint) => DeviceFingerprint = deviceFingerprint;
        internal string? DeviceFingerprint { get; }
        internal readonly CancellationTokenSource Replaced = new();
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Ready;
        public CancellationToken Replacement => Replaced.Token;
        public Task Completion => Finished.Task;
    }

    private readonly object _sync = new();
    private Lease? _active, _reserved;

    public bool IsOccupied
    {
        get { lock (_sync) return _active is not null || _reserved is not null; }
    }

    public Lease? Begin(string? deviceFingerprint = null)
    {
        lock (_sync)
            return _active is null && _reserved is null ? _active = new(deviceFingerprint) : null;
    }

    public Task? ReadReconnectCompletion(string deviceFingerprint)
    {
        lock (_sync)
            return _reserved is null && _active is { } current && current.DeviceFingerprint == deviceFingerprint
                ? current.Completion
                : null;
    }

    public bool IsSupersededReconnect(string deviceFingerprint)
    {
        lock (_sync)
        {
            var owner = _reserved ?? (_active is { Ready: true } ? _active : null);
            return owner?.DeviceFingerprint is { } fingerprint && fingerprint != deviceFingerprint;
        }
    }

    public Lease? ReadReady()
    {
        lock (_sync) return _reserved is null && _active is { Ready: true } ? _active : null;
    }

    public void MarkReady(Lease value)
    {
        lock (_sync) { if (_active == value) value.Ready = true; }
    }

    public void MarkStopping(Lease value)
    {
        lock (_sync) { if (_active == value) value.Ready = false; }
    }

    public Lease? ReserveReplacement(Lease expected, string? deviceFingerprint = null)
    {
        Lease successor;
        lock (_sync)
        {
            if (_active != expected || !expected.Ready || _reserved is not null) return null;
            successor = _reserved = new(deviceFingerprint);
        }
        expected.Replaced.Cancel();
        return successor;
    }

    public bool Promote(Lease successor)
    {
        lock (_sync)
        {
            if (_active is not null || _reserved != successor) return false;
            _reserved = null;
            _active = successor;
            return true;
        }
    }

    public void End(Lease value, bool clean = true, Action? onIdle = null)
    {
        lock (_sync)
        {
            if (_active == value)
            {
                _active = null;
                if (!clean) _reserved = null;
            }
            if (_reserved == value) _reserved = null;
            value.Finished.TrySetResult();
            if (_active is null && _reserved is null && clean) onIdle?.Invoke();
        }
    }
}
