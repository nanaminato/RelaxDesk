using System.Text.Json;
using Android.Content;
using RelaxDesk.Core;

namespace RelaxDesk.Mobile;

internal sealed record SavedHostEntry(string Name, string Host, int Port, string Fingerprint, string Username, long LastUsedUtcTicks)
{
    public DeviceRelayTarget? Relay { get; init; }
    public string? StunHost { get; init; }
}

/// <summary>
/// Persists saved Windows PC entries (excluding passwords) in private SharedPreferences.
/// </summary>
internal static class ConnectionStore
{
    const string PrefsName = "relaxdesk_hosts_v2";
    const string KeyEntries = "entries";
    const int MaxEntries = 32;

    public static List<SavedHostEntry> Load(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        string? json = prefs?.GetString(KeyEntries, null);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SavedHostEntry>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void SaveOrUpdate(Context context, SavedHostEntry entry, SavedHostEntry? previous = null)
    {
        var list = Load(context);
        if (entry.Relay is { } relay)
        {
            var stored = list.FirstOrDefault(candidate => Matches(candidate, entry))?.Relay;
            if (stored is not null && !stored.MatchesFingerprint(relay.HostFingerprint))
                throw new IOException("The directory returned a different Host fingerprint.");
        }
        list.RemoveAll(e => Matches(e, entry) || previous is not null && Matches(e, previous));
        list.Insert(0, entry);
        if (list.Count > MaxEntries) list.RemoveRange(MaxEntries, list.Count - MaxEntries);
        Persist(context, list);
    }

    internal static SavedHostEntry? FindRelay(Context context, DeviceRelayTarget relay) =>
        Load(context).FirstOrDefault(entry => entry.Relay is { } saved && SameRelayEndpoint(saved, relay) &&
            saved.MatchesFingerprint(relay.HostFingerprint));

    internal static bool SameRelayEndpoint(DeviceRelayTarget first, DeviceRelayTarget second) =>
        first.Directory.Origin == second.Directory.Origin && first.Directory.ServerId == second.Directory.ServerId &&
        first.DeviceId == second.DeviceId;

    public static void Delete(Context context, string host, int port)
    {
        var list = Load(context);
        list.RemoveAll(e => e.Relay is null && string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase) && e.Port == port);
        Persist(context, list);
    }

    public static void Delete(Context context, SavedHostEntry entry)
    {
        var list = Load(context);
        list.RemoveAll(candidate => Matches(candidate, entry));
        Persist(context, list);
    }

    static bool Matches(SavedHostEntry candidate, SavedHostEntry entry)
    {
        if (entry.Relay is { } relay)
            return candidate.Relay is { } other && SameRelayEndpoint(other, relay);
        return candidate.Relay is null && candidate.Port == entry.Port &&
            string.Equals(candidate.Host, entry.Host, StringComparison.OrdinalIgnoreCase);
    }

    static void Persist(Context context, List<SavedHostEntry> list)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutString(KeyEntries, JsonSerializer.Serialize(list));
        if (editor is null || !editor.Commit())
            throw new IOException("Could not save the host certificate and connection settings.");
    }
}
