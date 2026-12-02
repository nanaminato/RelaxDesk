namespace RelaxPack.Core;

public sealed record InstallerCatalog(string Language, Dictionary<string, string> Messages)
{
    public static void Validate(InstallerCatalog[]? catalogs)
    {
        if (catalogs is { Length: > 16 })
            throw new InvalidDataException("$.installerCatalogs supports up to 16 languages.");
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var catalog in catalogs ?? [])
        {
            if (catalog is null || !Paths.IsLanguageTag(catalog.Language) || !languages.Add(catalog.Language)
                || catalog.Messages is not { Count: > 0 and <= 128 })
                throw new InvalidDataException("$.installerCatalogs requires unique language tags and nonempty message maps.");
            foreach (var (key, value) in catalog.Messages)
                if (key.Length is < 1 or > 64 || !char.IsAsciiLetter(key[0]) || !key.All(char.IsAsciiLetterOrDigit)
                    || string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Contains('\0'))
                    throw new InvalidDataException($"Invalid installer catalog message: {catalog.Language}/{key}.");
        }
    }
}
