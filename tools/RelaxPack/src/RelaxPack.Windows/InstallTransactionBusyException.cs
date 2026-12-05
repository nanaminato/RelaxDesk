namespace RelaxPack.Windows;

public sealed class InstallTransactionBusyException(string directory, IOException innerException)
    : IOException($"Another setup operation is using {directory}. Wait for it to finish and retry.", innerException)
{
    public string Directory { get; } = directory;
}
