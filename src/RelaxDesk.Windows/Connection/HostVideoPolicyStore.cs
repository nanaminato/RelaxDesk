using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Connection;

public sealed class HostVideoPolicyStore(string file)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly string _path = Path.GetFullPath(file);

    public static HostVideoPolicyStore CurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "host-video-policy.json"));

    public VideoPolicy Load()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4096) throw new InvalidDataException("Host video policy is too large");
            return (JsonSerializer.Deserialize<VideoPolicy>(stream, Options) ??
                throw new InvalidDataException("Host video policy is empty")).Validate();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(VideoPolicy policy)
    {
        policy.Validate();
        string parent = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(parent);
        string temporary = Path.Combine(parent, $"host-video-policy-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(policy, Options));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
