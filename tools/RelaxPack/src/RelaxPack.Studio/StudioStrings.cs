using RelaxPack.Localization;

namespace RelaxPack.Studio;

internal static class StudioStrings
{
    private static readonly EmbeddedCatalog Catalog = new(typeof(StudioStrings).Assembly);

    public static IReadOnlyDictionary<string, string> GetMessages(string language) => Catalog.GetMessages(language);
}
