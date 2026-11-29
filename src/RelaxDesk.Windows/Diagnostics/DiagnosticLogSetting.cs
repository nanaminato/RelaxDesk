namespace RelaxDesk.Windows;

public sealed class DiagnosticLogSetting(string path)
{
    public static DiagnosticLogSetting Host { get; } = ForRole("host");
    public static DiagnosticLogSetting Viewer { get; } = ForRole("viewer");

    static DiagnosticLogSetting ForRole(string role) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences", role + "-diagnostic-logging"));

    public bool Enabled => File.Exists(path);

    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var marker = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write);
        }
        else
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) File.Delete(path);
        }
    }
}
