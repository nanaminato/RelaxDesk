namespace RelaxDesk.Windows.Diagnostics;

public enum DiagnosticLogLevel { Off, Standard, Detailed }

public sealed class DiagnosticLogSetting(string path, bool defaultEnabled = false)
{
    public static DiagnosticLogSetting Host { get; } = ForRole("host", true);
    public static DiagnosticLogSetting Viewer { get; } = ForRole("viewer", false);

    private static DiagnosticLogSetting ForRole(string role, bool defaultEnabled) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences", role + "-diagnostic-logging"), defaultEnabled);

    private string DisabledPath => path + ".off";

    // The Host logs by default so field failures are diagnosable; an explicit
    // "off" marker is the only way to disable it.
    public bool Enabled => Level != DiagnosticLogLevel.Off;
    public bool Detailed => Level == DiagnosticLogLevel.Detailed;

    public DiagnosticLogLevel Level
    {
        get
        {
            if (!File.Exists(path) && (!defaultEnabled || File.Exists(DisabledPath)))
                return DiagnosticLogLevel.Off;
            return File.Exists(path + ".detailed") ? DiagnosticLogLevel.Detailed : DiagnosticLogLevel.Standard;
        }
    }

    public void SetLevel(DiagnosticLogLevel level)
    {
        if (!Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(level));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string detailed = path + ".detailed";
        if (level == DiagnosticLogLevel.Off)
        {
            if (defaultEnabled) Touch(DisabledPath);
            File.Delete(path);
        }
        else
        {
            Touch(path);
            File.Delete(DisabledPath);
        }
        if (level == DiagnosticLogLevel.Detailed) Touch(detailed);
        else File.Delete(detailed);
    }

    private static void Touch(string marker)
    {
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write);
    }
}
