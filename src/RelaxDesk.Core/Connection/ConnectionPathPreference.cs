namespace RelaxDesk.Core.Connection;

public enum ConnectionPathPreference
{
    Automatic,
    DirectOnly,
    RelayOnly,
    SpecifiedDirect
}

public sealed class RequiredConnectionPathUnavailableException(ConnectionPathPreference preference, Exception? inner = null)
    : InvalidOperationException($"The required {preference} connection path is unavailable.", inner)
{
    public ConnectionPathPreference Preference { get; } = preference;
}
