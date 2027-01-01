using System.Text.Json;

namespace RelaxDesk.Mobile;

internal static class AndroidLocale
{
    public static Dictionary<string, string> Load(string code, IEnumerable<string> files, Func<string, Stream> open)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in files.Order(StringComparer.Ordinal))
        {
            if (!file.EndsWith(".json", StringComparison.Ordinal)) continue;
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!stem.StartsWith(code + ".", StringComparison.OrdinalIgnoreCase) || stem.EndsWith('.')) continue;

            using var stream = open(file);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Expected a translation map: {file}");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                string? value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                if (string.IsNullOrWhiteSpace(value) || !entries.TryAdd(property.Name, value))
                    throw new InvalidDataException($"Empty or duplicate translation: {file}/{property.Name}");
            }
        }
        return entries;
    }
}
