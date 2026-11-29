namespace RelaxDesk.Windows;

public sealed class DiagnosticLogSetting(string path, bool defaultEnabled = false)
{
    public static DiagnosticLogSetting Host { get; } = ForRole("host", true);
    public static DiagnosticLogSetting Viewer { get; } = ForRole("viewer", false);

    static DiagnosticLogSetting ForRole(string role, bool defaultEnabled) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences", role + "-diagnostic-logging"), defaultEnabled);

    string DisabledPath => path + ".off";

    // The Host logs by default so field failures are diagnosable; an explicit
    // "off" marker is the only way to disable it.
    public bool Enabled => File.Exists(path) || defaultEnabled && !File.Exists(DisabledPath);

    public void SetEnabled(bool enabled)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (enabled)
        {
            Directory.CreateDirectory(directory);
            using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write)) { }
            if (File.Exists(DisabledPath)) File.Delete(DisabledPath);
        }
        else
        {
            if (File.Exists(path)) File.Delete(path);
            if (defaultEnabled)
            {
                Directory.CreateDirectory(directory);
                using (new FileStream(DisabledPath, FileMode.OpenOrCreate, FileAccess.Write)) { }
            }
        }
    }
}
