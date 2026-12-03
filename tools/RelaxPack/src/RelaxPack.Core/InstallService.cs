using System.Text.Json.Serialization;

namespace RelaxPack.Core;

public sealed record InstallService(string Name, string DisplayName, string Executable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AutomaticStart = false)
{
    public static void Validate(InstallService[]? services, string productId, string? scope)
    {
        if (services is { Length: > 16 } || (scope != "machine" && services is { Length: > 0 }))
            throw new InvalidDataException("Services require machine scope. At most 16 services are supported.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in services ?? [])
        {
            if (service is null || !Paths.IsProductId(service.Name)
                || !service.Name.StartsWith(productId + ".", StringComparison.OrdinalIgnoreCase) || !names.Add(service.Name)
                || string.IsNullOrWhiteSpace(service.DisplayName) || service.DisplayName.Length > 120
                || service.DisplayName.StartsWith('@') || service.DisplayName.Any(char.IsControl))
                throw new InvalidDataException("$.services requires unique service names prefixed with the product ID and a display name.");
            Paths.ValidatePayloadPath(service.Executable);
            if (!Path.GetExtension(service.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Service executable must be a packaged .exe.");
        }
    }
}
