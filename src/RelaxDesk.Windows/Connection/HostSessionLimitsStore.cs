using System.Globalization;
using System.Text.Json;

namespace RelaxDesk.Windows.Connection;

public sealed record HostSessionLimits(int MaximumMinutes = 0, int IdleMinutes = 0)
{
    public HostSessionLimits Validate()
    {
        if (MaximumMinutes is < 0 or > 1440 || IdleMinutes is < 0 or > 1440)
            throw new InvalidDataException("Session limits must be between 0 and 1440 minutes.");
        return this;
    }

    public static int ParseMinutes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes is < 0 or > 1440)
            throw new InvalidDataException("Session limits must be between 0 and 1440 minutes.");
        return minutes;
    }
}

public sealed class HostSessionLimitsStore(string path)
{
    public static HostSessionLimitsStore CurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "host-session-limits.json"));

    public HostSessionLimits Load()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4096) throw new InvalidDataException("Host session limits file is too large.");
            return (JsonSerializer.Deserialize<HostSessionLimits>(stream) ??
                throw new InvalidDataException("Host session limits file is empty.")).Validate();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(HostSessionLimits limits)
    {
        limits.Validate();
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"host-session-limits-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(limits));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
