using Avalonia.Controls;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    internal static void CheckTranslations()
    {
        var languages = LocalizationManager.Current;
        string original = languages.CurrentLanguageCode;
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Languages-");
        try
        {
            var library = new DesktopLibrary(root.FullName);
            foreach (string code in new[] { "en", "es", "fr", "ja", "zh-CN" })
            {
                if (!languages.SetLanguage(code, persist: false)) throw new IOException("Missing language " + code);
                var window = new SessionWindow(null, library);
                try
                {
                    if (window.Title != Strings.Get("Desktop.Title") ||
                        window._connect.Content as string != Strings.Get("Desktop.Connect") ||
                        window._password.Parent is not StackPanel passwordField ||
                        passwordField.Children[0] is not TextBlock label ||
                        label.Text != Strings.Get("Viewer.Password").Replace("_", "") ||
                        !Strings.Format("Desktop.Progress", 1, 2, 3.25, 4.50).Contains("1/2", StringComparison.Ordinal))
                        throw new IOException("Invalid session resources for " + code);
                }
                finally { window.Close(); }
            }
        }
        finally
        {
            languages.SetLanguage(original, persist: false);
            root.Delete(true);
        }
        Console.WriteLine("PASS Avalonia desktop resources in five languages");
    }
}
