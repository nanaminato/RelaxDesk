using System.Text.Json;
using Android.Content;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

/// <summary>Persists saved Windows PCs without passwords in private SharedPreferences.</summary>
internal static class ConnectionStore
{
    const string PrefsName = "relaxdesk_hosts_v2";
    const string KeyEntries = "entries";
    static readonly object Sync = new();

    public static List<SavedHostEntry> Load(Context context)
    {
        lock (Sync)
        {
            using var prefs = Preferences(context);
            try
            {
                var document = Read(prefs);
                if (document.Format != SavedHostDocument.CurrentFormat) Persist(prefs, document);
                return document.Entries;
            }
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException)
            {
                return [];
            }
        }
    }

    public static void SaveOrUpdate(Context context, SavedHostEntry entry, SavedHostEntry? previous = null) =>
        Update(context, list =>
        {
            var original = list.FirstOrDefault(candidate => candidate.Id == (previous ?? entry).Id);
            var matching = list.FirstOrDefault(candidate => Matches(candidate, entry));
            if (original is not null && matching is not null && original.Id != matching.Id)
                throw new IOException("Another saved Host uses this address.");
            if (entry.Relay is { } relay && matching?.Relay is { } stored &&
                !stored.MatchesFingerprint(relay.HostFingerprint))
                throw new IOException("The directory returned a different Host fingerprint.");
            if (matching is { Fingerprint.Length: > 0 } && entry.Fingerprint.Length > 0 &&
                !string.Equals(entry.Fingerprint, matching.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The saved Host fingerprint changed.");
            original ??= matching;
            if (original is not null) list.Remove(original);
            list.Insert(0, entry with { Id = original?.Id ?? Guid.NewGuid() });
            if (list.Count > SavedHostDocument.MaximumEntries) list.RemoveAt(list.Count - 1);
            if (original is not null && (!Matches(original, entry) ||
                original.Fingerprint.Length > 0 && entry.Fingerprint.Length == 0))
                AndroidDefaultNetworkWatch.DirectPaths.Forget(original.Id);
        });

    internal static SavedHostEntry? FindRelay(Context context, DeviceRelayTarget relay) =>
        Load(context).FirstOrDefault(entry => entry.Relay is { } saved && SameRelayEndpoint(saved, relay) &&
            saved.MatchesFingerprint(relay.HostFingerprint));

    internal static SavedHostEntry? FindDirect(Context context, string host, int port) =>
        Load(context).FirstOrDefault(entry => entry.Relay is null && entry.Port == port &&
            string.Equals(entry.Host, host, StringComparison.OrdinalIgnoreCase));

    internal static bool SameRelayEndpoint(DeviceRelayTarget first, DeviceRelayTarget second) =>
        first.Directory.Origin == second.Directory.Origin && first.Directory.ServerId == second.Directory.ServerId &&
        first.DeviceId == second.DeviceId;

    internal static void UpdateServerDirectory(Context context, DeviceDirectorySettings server) => Update(context, list =>
    {
        static DeviceRelayTarget UpdateTarget(DeviceRelayTarget route, DeviceDirectorySettings current)
        {
            if (!DeviceDirectoryCatalog.Same(route.Directory, current)) return route;
            return route with
            {
                Directory = route.Directory with
                {
                    UseSystemProxy = current.UseSystemProxy,
                    CertificateSha256 = current.CertificateSha256 ?? route.Directory.CertificateSha256
                }
            };
        }
        for (int index = 0; index < list.Count; index++)
        {
            var entry = list[index];
            var relay = entry.Relay is { } route ? UpdateTarget(route, server) : null;
            var aliases = entry.AdditionalDirectoryAliases?.Select(alias => UpdateTarget(alias, server)).ToArray();
            if (relay != entry.Relay || !(aliases ?? []).SequenceEqual(entry.AdditionalDirectoryAliases ?? []))
                list[index] = entry with { Relay = relay, AdditionalDirectoryAliases = aliases };
        }
    });

    public static void Delete(Context context, SavedHostEntry entry)
    {
        Update(context, list => list.RemoveAll(candidate => candidate.Id == entry.Id ||
            entry.Id == Guid.Empty && Matches(candidate, entry)));
        AndroidDefaultNetworkWatch.DirectPaths.Forget(entry.Id);
        DeviceThumbnailStore.Delete(context, entry.Id);
    }

    static bool Matches(SavedHostEntry candidate, SavedHostEntry entry) =>
        entry.Relay is { } relay
            ? candidate.Relay is { } other && SameRelayEndpoint(other, relay)
            : candidate.Relay is null && candidate.Port == entry.Port &&
                string.Equals(candidate.Host, entry.Host, StringComparison.OrdinalIgnoreCase);

    static ISharedPreferences Preferences(Context context) =>
        context.GetSharedPreferences(PrefsName, FileCreationMode.Private) ??
        throw new IOException("Saved host settings are unavailable.");

    static SavedHostDocument Read(ISharedPreferences prefs)
    {
        try { return SavedHostDocument.Read(prefs.GetString(KeyEntries, null)); }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        { throw new IOException("Saved host settings are invalid.", error); }
    }

    static void Update(Context context, Action<List<SavedHostEntry>> change)
    {
        lock (Sync)
        {
            using var prefs = Preferences(context);
            var document = Read(prefs);
            change(document.Entries);
            Persist(prefs, document);
        }
    }

    static void Persist(ISharedPreferences prefs, SavedHostDocument document)
    {
        using var editor = prefs.Edit();
        editor?.PutString(KeyEntries, document.Write());
        if (editor is null || !editor.Commit())
            throw new IOException("Could not save the host certificate and connection settings.");
    }
}
