using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private sealed record AccessEntry(DateTimeOffset Time, string Kind, string Device);
    private readonly List<AccessEntry> _activity = [];
    private string? _activityPath;
    private static readonly string[] ActivityKinds = ["Approved", "Locked", "SignInOk", "Rejected", "Ended", "Closed"];

    private void ConfigureAccessHistory(bool persist)
    {
        accessAlert.Click += (_, _) =>
        {
            SelectSettingsCategory(SettingsCategory.Access);
            accessAlert.Visibility = Visibility.Collapsed;
            accessHistory.BringIntoView();
        };
        ShowHistory();
        if (!persist) return;
        _activityPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk", "access-history.json");
        try
        {
            if (new FileInfo(_activityPath) is { Exists: true, Length: < 65536 })
                _activity.AddRange((JsonSerializer.Deserialize<AccessEntry[]>(File.ReadAllBytes(_activityPath)) ?? [])
                    .Where(e => e is not null && ActivityKinds.Contains(e.Kind) && e.Device is { Length: <= 8 } &&
                        e.Device.All(char.IsAsciiHexDigit)).Take(50));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        ShowHistory();
        Loaded += async (_, _) =>
        {
            var reports = await Task.Run(BootHistory);
            foreach (var item in reports.OrderBy(e => e.Time))
                if (!_activity.Contains(item)) AddEntry(item);
        };
    }

    private static List<AccessEntry> BootHistory()
    {
        List<AccessEntry> result = [];
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName,
                "*[System[Provider[@Name='RelaxDeskBroker'] and TimeCreated[timediff(@SystemTime) <= 86400000]]]")
                { ReverseDirection = true });
            for (int i = 0; i < 100 && result.Count < 20; i++)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                if (record.TimeCreated is not { } time || record.Properties.FirstOrDefault()?.Value is not string message) continue;
                if (message == "signin_rejected") result.Add(new(time, "Rejected", ""));
                const string prefix = "signin_authorized device=";
                if (message.StartsWith(prefix, StringComparison.Ordinal) && message.Length >= prefix.Length + 8 &&
                    message.Substring(prefix.Length, 8) is { } suffix && suffix.All(char.IsAsciiHexDigit))
                    result.Add(new(time, "SignInOk", suffix));
            }
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return result;
    }

    private void ObserveAccess(HostEvent change)
    {
        string? kind = change.Kind switch
        {
            "approved" => "Approved", "locked-console-approved" => "Locked",
            "denied" or "access-rejected" => "Rejected", "access-expired" => "Ended",
            "session-ended" when _activeInput && change.SessionId == _displayedSessionId => "Closed",
            _ => null
        };
        if (kind is null) return;
        string? device = kind == "Closed" ? _activeDeviceFingerprint : change.DeviceFingerprint;
        AddEntry(new(DateTimeOffset.UtcNow, kind, DeviceTrustStore.IsFingerprint(device) ? device![^8..] : ""));
    }

    private void AddEntry(AccessEntry entry)
    {
        _activity.Add(entry);
        _activity.Sort((a, b) => b.Time.CompareTo(a.Time));
        if (_activity.Count > 50) _activity.RemoveRange(50, _activity.Count - 50);
        if (entry.Kind is "Rejected" or "Ended")
        {
            LocalizedText.Bind(accessAlert, "Content", entry.Kind == "Ended" ? "Ua.ExpiryAlert" : "Ua.Alert", entry.Time.LocalDateTime.ToString("g"));
            accessAlert.Visibility = Visibility.Visible;
        }
        ShowHistory();
        if (_activityPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_activityPath)!);
            File.WriteAllBytes(_activityPath, JsonSerializer.SerializeToUtf8Bytes(_activity));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { accessNotice.Text = Strings.Get("Ua.HistoryFailed"); }
    }

    private void ShowHistory() => LocalizedText.Bind(accessHistory, "Text", () => _activity.Count == 0
        ? Strings.Get("Ua.Empty")
        : string.Join("\n", _activity.Select(e => $"{e.Time.LocalDateTime:g}    {Strings.Get("Ua." + e.Kind)}    {e.Device}")));
}
