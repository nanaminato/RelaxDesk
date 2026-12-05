using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;

namespace RelaxPack.Localization;

public sealed class EmbeddedCatalog(Assembly assembly)
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> catalogs =
        new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> GetMessages(string language) =>
        catalogs.GetOrAdd(language, Load);

    private IReadOnlyDictionary<string, string> Load(string language)
    {
        using var resource = assembly.GetManifestResourceStream($"Locales.{language}.json")
            ?? throw new InvalidOperationException($"Missing built-in language resource: {language}");
        var messages = JsonSerializer.Deserialize(resource, CatalogJson.Default.DictionaryStringString)
            ?? throw new InvalidDataException($"Empty built-in language resource: {language}");
        return new ReadOnlyDictionary<string, string>(messages);
    }
}
