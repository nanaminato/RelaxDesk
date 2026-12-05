namespace RelaxPack.Windows;

public sealed class RegistryValueConflictException(string hive, string key, string valueName)
    : IOException($"Registry value is unowned or was modified: {hive}/{key} ({valueName}).")
{
    public string Hive { get; } = hive;
    public string Key { get; } = key;
    public string ValueName { get; } = valueName;
}
