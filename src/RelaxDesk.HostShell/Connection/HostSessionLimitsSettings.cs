using RelaxDesk.SharedUI;
using System.Globalization;
using System.IO;
using System.Text.Json;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private void ConfigureSessionLimits(HostSessionLimitsStore store)
    {
        try
        {
            var limits = store.Load();
            maximumSessionMinutes.Text = limits.MaximumMinutes.ToString(CultureInfo.InvariantCulture);
            idleSessionMinutes.Text = limits.IdleMinutes.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            LocalizedText.Bind(sessionLimitsNotice, "Text", "Host.SessionLimitsIoError");
        }

        saveSessionLimits.Click += (_, _) =>
        {
            try
            {
                store.Save(new(HostSessionLimits.ParseMinutes(maximumSessionMinutes.Text),
                    HostSessionLimits.ParseMinutes(idleSessionMinutes.Text)));
                LocalizedText.Bind(sessionLimitsNotice, "Text", "Host.SessionLimitsSaved");
            }
            catch (InvalidDataException)
            {
                LocalizedText.Bind(sessionLimitsNotice, "Text", "Host.SessionLimitsInvalid");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LocalizedText.Bind(sessionLimitsNotice, "Text", "Host.SessionLimitsIoError");
            }
        };
    }
}
