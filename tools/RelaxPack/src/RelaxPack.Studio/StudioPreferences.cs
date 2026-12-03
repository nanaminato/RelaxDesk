using System.IO;
using RelaxPack.Core;
using RelaxPack.Localization;

namespace RelaxPack.Studio;

internal sealed class StudioPreferences(string languagePath)
{
    public string? ReadLanguage()
    {
        Paths.NoLinks(languagePath);
        var file = new FileInfo(languagePath);
        if (!file.Exists || file.Length > 64)
            return null;
        string language = File.ReadAllText(languagePath).Trim();
        return Catalog.Languages.FirstOrDefault(tag => tag.Equals(language, StringComparison.OrdinalIgnoreCase));
    }

    public void SaveLanguage(string? language)
    {
        Paths.NoLinks(languagePath);
        Directory.CreateDirectory(Path.GetDirectoryName(languagePath)!);
        string temporary = languagePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(language);
            File.Move(temporary, languagePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
