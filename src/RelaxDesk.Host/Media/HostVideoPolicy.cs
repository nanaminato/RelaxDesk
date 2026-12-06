using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core;

namespace RelaxDesk.Host;

internal static class HostVideoPolicy
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static VideoPolicy Load(string backend, bool synthetic)
    {
        if (synthetic)
            return backend == "test-video-policy" ? new(15, 2_000_000, 720) : new();
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk", "host-video-policy.json");
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 4096) throw new InvalidDataException("Host video policy is too large");
            return (JsonSerializer.Deserialize<VideoPolicy>(stream, Options) ??
                throw new InvalidDataException("Host video policy is empty")).Validate();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }
}
