using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelaxPack.Localization;

public sealed class Catalog
{
    public static IReadOnlyList<string> Languages { get; } = ["en-US", "zh-CN", "zh-TW", "ja-JP"];

    private static readonly EmbeddedCatalog BuiltIn = new(typeof(Catalog).Assembly);
    private readonly string language;

    private readonly Dictionary<string, string>? external;
    private readonly IReadOnlyDictionary<string, string>? embedded;

    public Catalog(string? language = null, string? externalPath = null, IReadOnlyDictionary<string, string>? embedded = null)
    {
        this.embedded = embedded;
        string name = language ?? CultureInfo.CurrentUICulture.Name;
        this.language = Languages.FirstOrDefault(item => item.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? ResolveLanguage(name);
        if (externalPath is not null)
        {
            using var stream = File.OpenRead(externalPath);
            if (stream.Length > 1024 * 1024)
                throw new InvalidDataException("Language catalog exceeds 1 MiB.");
            external = JsonSerializer.Deserialize(stream, CatalogJson.Default.DictionaryStringString);
        }
    }

    private static string ResolveLanguage(string name)
    {
        string[] parts = name.ToLowerInvariant().Split('-');
        return parts[0] switch
        {
            "zh" when parts.Any(part => part is "hant" or "hk" or "mo" or "tw") => "zh-TW",
            "zh" => "zh-CN",
            "ja" => "ja-JP",
            _ => "en-US"
        };
    }

    public string DefaultLanguage => language;

    public string this[string key] => external is not null && external.TryGetValue(key, out string? value)
        && !string.IsNullOrWhiteSpace(value) ? value
        : embedded is not null && embedded.TryGetValue(key, out string? translated) ? translated
        : BuiltIn.GetMessages(language)[key];
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class CatalogJson : JsonSerializerContext;
