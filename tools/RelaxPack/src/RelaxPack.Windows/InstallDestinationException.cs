namespace RelaxPack.Windows;

public enum InstallDestinationFailure
{
    LocalFixedDriveRequired,
    NestedInstallation,
    MachineDirectoryForUserPackage
}

public sealed class InstallDestinationException(InstallDestinationFailure failure, string destination, string message)
    : IOException(message)
{
    public InstallDestinationFailure Failure { get; } = failure;
    public string Destination { get; } = destination;
}
