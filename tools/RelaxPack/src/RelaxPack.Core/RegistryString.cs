using System.Globalization;
using System.Text.Json.Serialization;

namespace RelaxPack.Core;

public sealed record RegistryString(string Key, string Name, string Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Dword = false)
{
    public object ToNativeValue() => Dword ? unchecked((int)uint.Parse(Value, NumberStyles.None, CultureInfo.InvariantCulture)) : Value;

    public static void Validate(RegistryString[]? entries, bool allowEnvironment = false)
    {
        if (entries is not null && entries.Length > (allowEnvironment ? 256 : 128))
            throw new InvalidDataException("Too many registry values.");
        var keys = new HashSet<(string Key, string Name)>();
        foreach (var entry in entries ?? [])
        {
            if (entry is null || entry.Key is not { Length: > 9 and <= 240 }
                || !(entry.Key.StartsWith("Software/", StringComparison.OrdinalIgnoreCase)
                     || (allowEnvironment && entry.Key.Equals("Environment", StringComparison.OrdinalIgnoreCase)
                         && UserEnvironmentVariable.IsValidName(entry.Name)))
                || entry.Name is not { Length: <= 128 } || entry.Name.Any(char.IsControl)
                || entry.Value is not { Length: <= 16384 } || entry.Value.Contains('\0')
                || !keys.Add((entry.Key.ToUpperInvariant(), entry.Name.ToUpperInvariant())))
                throw new InvalidDataException("Expected unique permitted per-user registry values.");
            if (entry.Dword && (entry.Key.Equals("Environment", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(entry.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                throw new InvalidDataException("A DWORD registry value must be an unsigned decimal integer from 0 to 4294967295 under Software/.");
            Paths.ValidateRelative(entry.Key);
        }
    }
}

public sealed record UserEnvironmentVariable(string Name, string Value)
{
    internal static bool IsValidName(string? name) => name is { Length: > 0 and <= 128 }
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static void Validate(UserEnvironmentVariable[]? entries)
    {
        if (entries is { Length: > 128 })
            throw new InvalidDataException("At most 128 environment variables are supported.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries ?? [])
            if (entry is null || !IsValidName(entry.Name) || !names.Add(entry.Name)
                || entry.Value is not { Length: <= 16384 } || entry.Value.Contains('\0'))
                throw new InvalidDataException("$.environmentVariables requires unique variable names and string values.");
    }
}
