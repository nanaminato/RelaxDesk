using System.Text.Json.Serialization;

namespace RelaxPack.Core;

public sealed record InstallService(string Name, string DisplayName, string Executable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AutomaticStart = false)
{
    public static void Validate(InstallService[]? services, string productId, string? scope)
    {
        if (services is not { Length: > 0 })
            return;
        if (scope != "machine")
            throw ProjectValidation.Error("$.scope", "Select machine scope to install Windows services.");
        if (services.Length > 16)
            throw ProjectValidation.Error("$.services", "Configure at most 16 Windows services.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < services.Length; index++)
        {
            var service = services[index];
            string field = $"$.services[{index}]";
            if (service is null)
                throw ProjectValidation.Error(field, "Supply a service object or remove this entry.");
            if (!Paths.IsProductId(service.Name) || !service.Name.StartsWith(productId + ".", StringComparison.OrdinalIgnoreCase)
                || !names.Add(service.Name))
                throw ProjectValidation.Error(field + ".name", $"Choose a unique service name with the prefix '{productId}.' and at most 80 characters.");
            if (string.IsNullOrWhiteSpace(service.DisplayName) || service.DisplayName.Length > 120
                || service.DisplayName.StartsWith('@') || service.DisplayName.Any(char.IsControl))
                throw ProjectValidation.Error(field + ".displayName", "Use a display name of at most 120 characters without control characters or a leading @.");
            try
            {
                Paths.ValidatePayloadPath(service.Executable);
            }
            catch (InvalidDataException error)
            {
                throw ProjectValidation.Error(field + ".executable", error.Message);
            }
            if (!Path.GetExtension(service.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw ProjectValidation.Error(field + ".executable", "Choose a packaged .exe for the Windows service.");
        }
    }
}
