using System.Globalization;
using System.Text.Json.Serialization;

namespace RelaxPack.Core;

public sealed record RegistryString(string Key, string Name, string Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Dword = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Qword = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExpandString = false)
{
    public sealed record ExpandableValue(string Text);

    public object ToNativeValue()
    {
        if (Dword)
            return unchecked((int)uint.Parse(Value, NumberStyles.None, CultureInfo.InvariantCulture));
        if (Qword)
            return unchecked((long)ulong.Parse(Value, NumberStyles.None, CultureInfo.InvariantCulture));
        return ExpandString ? new ExpandableValue(Value) : Value;
    }

    public static void Validate(RegistryString[]? entries, bool allowEnvironment = false)
    {
        if (entries is null)
            return;
        int limit = allowEnvironment ? 256 : 128;
        if (entries.Length > limit)
            throw ProjectValidation.Error("$.registry", $"Configure at most {limit} registry values.");
        var keys = new HashSet<(string Key, string Name)>();
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            string field = $"$.registry[{index}]";
            if (entry is null)
                throw ProjectValidation.Error(field, "Supply a registry value object or remove this entry.");
            bool environment = allowEnvironment && string.Equals(entry.Key, "Environment", StringComparison.OrdinalIgnoreCase);
            if (entry.Key is not { Length: > 9 and <= 240 }
                || (!environment && !entry.Key.StartsWith("Software/", StringComparison.OrdinalIgnoreCase)))
                throw ProjectValidation.Error(field + ".key", "Use a permitted per-user key under Software/.");
            if (entry.Name is not { Length: <= 128 } || entry.Name.Any(char.IsControl)
                || (environment && !UserEnvironmentVariable.IsValidName(entry.Name)))
                throw ProjectValidation.Error(field + ".name", "Use a valid value name of at most 128 characters without control characters.");
            if (entry.Value is not { Length: <= 16384 } || entry.Value.Contains('\0'))
                throw ProjectValidation.Error(field + ".value", "Use a string of at most 16384 characters without NUL.");
            if (!keys.Add((entry.Key.ToUpperInvariant(), entry.Name.ToUpperInvariant())))
                throw ProjectValidation.Error(field + ".name", "Remove the duplicate key and value name or choose a unique name.");
            if (entry.Dword && environment)
                throw ProjectValidation.Error(field + ".dword", "Use a string for environment variables.");
            if (entry.Dword && !uint.TryParse(entry.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw ProjectValidation.Error(field + ".value", "Use an unsigned decimal integer from 0 to 4294967295 for DWORD values.");
            if (entry.Qword && (entry.Dword || environment))
                throw ProjectValidation.Error(field + ".qword", "QWORD requires a registry value with DWORD disabled.");
            if (entry.Qword && !ulong.TryParse(entry.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw ProjectValidation.Error(field + ".value", "Use an unsigned decimal integer from 0 to 18446744073709551615 for QWORD values.");
            if (entry.ExpandString && (entry.Dword || entry.Qword || environment))
                throw ProjectValidation.Error(field + ".expandString", "Use expandable strings only for registry values with both integer types disabled.");
            try
            {
                Paths.ValidateRelative(entry.Key);
            }
            catch (InvalidDataException error)
            {
                throw ProjectValidation.Error(field + ".key", error.Message);
            }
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
        if (entries is null)
            return;
        if (entries.Length > 128)
            throw ProjectValidation.Error("$.environmentVariables", "Configure at most 128 environment variables.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            string field = $"$.environmentVariables[{index}]";
            if (entry is null)
                throw ProjectValidation.Error(field, "Supply an environment variable object or remove this entry.");
            if (!IsValidName(entry.Name) || !names.Add(entry.Name))
                throw ProjectValidation.Error(field + ".name", "Use a unique name starting with an ASCII letter or underscore, followed by letters, digits, or underscores.");
            if (entry.Value is not { Length: <= 16384 } || entry.Value.Contains('\0'))
                throw ProjectValidation.Error(field + ".value", "Use a string of at most 16384 characters without NUL.");
        }
    }
}
