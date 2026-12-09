using System.Net;
using System.Text.Json;

namespace RelaxDesk.Core.Connection;

public sealed record TrustedDevice(string Fingerprint, string? Address = null, string? Platform = null);

public sealed class DeviceTrustStore(string file, SemaphoreSlim? operationGate = null)
{
    private const int MaximumEntries = 32;
    private const int MaximumBytes = 64 * 1024;
    private readonly string _path = Path.GetFullPath(file);
    private readonly SemaphoreSlim _operations = operationGate ?? new(1);

    public static DeviceTrustStore CurrentUser() => ForLocalAppData(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public static DeviceTrustStore ForLocalAppData(string directory) =>
        new(Path.Combine(directory, "RelaxDesk", "device-trust-v6.json"));

    public static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');

    public Task<string[]> Load() => Run(() => Fingerprints(Read()));
    public bool IsTrusted(string fingerprint) =>
        IsFingerprint(fingerprint) && Array.Exists(Read(), device => device.Fingerprint == fingerprint);
    public Task<TrustedDevice[]> LoadDevices() => Run(Read);
    public Task<string[]> Clear() => Run(() => Fingerprints(Write([])));
    public Task<string[]> Save(string fingerprint, string? address = null, string? platform = null) => Run(() =>
    {
        Validate(fingerprint);
        var previous = Read();
        var existing = Array.Find(previous, entry => entry.Fingerprint == fingerprint);
        var updated = new TrustedDevice(fingerprint, NormalizeAddress(address) ?? existing?.Address,
            NormalizePlatform(platform) ?? existing?.Platform);
        var items = previous.Where(entry => entry.Fingerprint != fingerprint).Prepend(updated).ToArray();
        if (items.Length > MaximumEntries) throw new IOException("Trusted device list is full");
        return Fingerprints(Write(items));
    });

    public Task<TrustedDevice[]> UpdateDetails(string fingerprint, string? address, string? platform) => Run(() =>
    {
        var entries = Read();
        int index = Array.FindIndex(entries, entry => entry.Fingerprint == fingerprint);
        if (index < 0) return entries;
        var existing = entries[index];
        var updated = existing with
        {
            Address = NormalizeAddress(address) ?? existing.Address,
            Platform = NormalizePlatform(platform) ?? existing.Platform
        };
        if (updated == existing) return entries;
        entries[index] = updated;
        return Write(entries);
    });

    public Task<string[]> Remove(string fingerprint) => Run(() =>
    {
        if (!IsFingerprint(fingerprint)) throw new ArgumentException("Invalid device fingerprint", nameof(fingerprint));
        var previous = Read();
        var next = previous.Where(entry => entry.Fingerprint != fingerprint).ToArray();
        return Fingerprints(next.Length == previous.Length ? previous : Write(next));
    });

    private async Task<T> Run<T>(Func<T> action)
    {
        await _operations.WaitAsync();
        try { return await Task.Run(action); }
        finally { _operations.Release(); }
    }

    private TrustedDevice[] Read()
    {
        Guard();
        if (!File.Exists(_path)) return [];
        using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is < 2 or > MaximumBytes) throw new InvalidDataException("Device trust file length invalid");
        var records = JsonSerializer.Deserialize<JsonElement[]>(input) ?? throw new InvalidDataException("Missing device trust records");
        if (records.Length > MaximumEntries) throw new InvalidDataException("Too many device trust records");
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        var devices = new TrustedDevice[records.Length];
        for (int i = 0; i < records.Length; i++)
        {
            var item = records[i];
            var entry = item.ValueKind switch
            {
                JsonValueKind.String => new TrustedDevice(item.GetString()!),
                JsonValueKind.Object => item.Deserialize<TrustedDevice>()!,
                _ => throw new InvalidDataException("Invalid device trust record")
            };
            Validate(entry.Fingerprint);
            if (!fingerprints.Add(entry.Fingerprint)) throw new InvalidDataException("Duplicate trusted device");
            devices[i] = entry with { Address = NormalizeAddress(entry.Address), Platform = NormalizePlatform(entry.Platform) };
        }
        return devices;
    }

    private static string[] Fingerprints(TrustedDevice[] entries) => Array.ConvertAll(entries, entry => entry.Fingerprint);

    private static string? NormalizeAddress(string? value) => IPAddress.TryParse(value, out var address)
        ? (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString() : null;

    private static string? NormalizePlatform(string? value) => value is "Windows" or "Android" ? value : null;

    private static void Validate(string? fingerprint)
    {
        if (!IsFingerprint(fingerprint)) throw new InvalidDataException("Invalid trusted device fingerprint");
    }

    private TrustedDevice[] Write(TrustedDevice[] entries)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Device trust file too large");
        Guard();
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        Guard();
        string temporary = Path.Combine(directory, $"full-control-trust-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            Guard();
            File.Move(temporary, _path, true);
            return entries;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void Guard()
    {
        if (Directory.Exists(_path)) throw new IOException("Device trust path is a directory");
        for (string? current = _path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Device trust path is redirected");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
