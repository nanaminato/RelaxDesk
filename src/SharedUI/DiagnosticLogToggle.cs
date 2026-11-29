using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;

namespace RelaxDesk.SharedUI;

internal static class DiagnosticLogToggle
{
    internal static void Bind(CheckBox check, DiagnosticLogSetting setting)
    {
        bool saved = setting.Enabled;
        check.IsChecked = saved;
        check.Click += (_, _) =>
        {
            try
            {
                setting.SetEnabled(check.IsChecked == true);
                saved = check.IsChecked == true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                check.IsChecked = saved;
                MessageBox.Show(Window.GetWindow(check), Strings.Get("Diagnostics.LoggingSaveFailed"),
                    Strings.Get("Host.DiagnosticsAndLogs"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
    }
}
