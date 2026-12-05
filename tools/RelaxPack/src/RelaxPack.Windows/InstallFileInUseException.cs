namespace RelaxPack.Windows;

public sealed class InstallFileInUseException(string relativePath, IOException innerException)
    : IOException($"Cannot replace {relativePath}. Close the application and retry. {innerException.Message}", innerException)
{
    public string RelativePath { get; } = relativePath;
}
