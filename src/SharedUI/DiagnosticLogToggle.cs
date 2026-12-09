using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.SharedUI;

internal static class DiagnosticLogToggle
{
    internal static void Bind(ComboBox selector, DiagnosticLogSetting setting)
    {
        System.Windows.Automation.AutomationProperties.SetName(selector, Strings.Get("Diagnostics.EnableLogging"));
        foreach (var level in Enum.GetValues<DiagnosticLogLevel>())
            selector.Items.Add(LocalizedText.Bind(new ComboBoxItem(), "Content", $"Diagnostics.Level{level}"));
        var saved = setting.Level;
        selector.SelectedIndex = (int)saved;
        selector.DropDownOpened += (_, _) =>
        {
            saved = setting.Level;
            selector.SelectedIndex = (int)saved;
        };
        selector.SelectionChanged += (_, _) =>
        {
            var level = (DiagnosticLogLevel)selector.SelectedIndex;
            if (level == saved || selector.SelectedIndex < 0) return;
            try
            {
                setting.SetLevel(level);
                saved = level;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                selector.SelectedIndex = (int)saved;
                MessageBox.Show(Window.GetWindow(selector), Strings.Get("Diagnostics.LoggingSaveFailed"),
                    Strings.Get("Host.DiagnosticsAndLogs"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
    }
}
