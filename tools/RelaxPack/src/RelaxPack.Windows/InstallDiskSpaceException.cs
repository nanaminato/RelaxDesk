namespace RelaxPack.Windows;

public sealed class InstallDiskSpaceException(string drive, long requiredBytes, long availableBytes)
    : IOException($"Insufficient space on {drive}: staging needs at least {requiredBytes} bytes; {availableBytes} bytes are available.")
{
    public string Drive { get; } = drive;
    public long RequiredBytes { get; } = requiredBytes;
    public long AvailableBytes { get; } = availableBytes;
}
