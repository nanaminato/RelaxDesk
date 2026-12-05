namespace RelaxPack.Core;

public sealed record InstallerCatalog(string Language, Dictionary<string, string> Messages)
{
    public static void Validate(InstallerCatalog[]? catalogs)
    {
        if (catalogs is { Length: > 16 })
            throw ProjectValidation.Error("$.installerCatalogs", "Configure at most 16 installer languages.");
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var catalog in catalogs ?? [])
        {
            string field = $"$.installerCatalogs[{languages.Count}]";
            if (catalog is null)
                throw ProjectValidation.Error(field, "Supply an installer catalog object or remove this entry.");
            if (!Paths.IsLanguageTag(catalog.Language) || !languages.Add(catalog.Language))
                throw ProjectValidation.Error(field + ".language", "Use a unique language tag.");
            if (catalog.Messages is not { Count: > 0 and <= 128 })
                throw ProjectValidation.Error(field + ".messages", "Provide between 1 and 128 installer messages.");
            foreach (var (key, value) in catalog.Messages)
            {
                if (key.Length is < 1 or > 64 || !char.IsAsciiLetter(key[0]) || !key.All(char.IsAsciiLetterOrDigit))
                    throw ProjectValidation.Error(field + ".messages", "Use message keys that start with a letter and contain at most 64 ASCII letters or digits.");
                if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Contains('\0'))
                    throw ProjectValidation.Error(field + ".messages." + key, "Enter a message of up to 512 characters without NUL.");
            }
        }
    }
}
