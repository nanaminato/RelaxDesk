using System.Text.Json;
using Android.Content;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

/// <summary>Persists Relay servers independently of saved PCs and migrates the old single-server settings.</summary>
internal static class RelayServerStore
{
    const string PrefsName = "relaxdesk_relay_servers_v1";
    const string KeyServers = "servers";
    static readonly object Sync = new();

    public static List<DeviceDirectorySettings> Load(Context context)
    {
        lock (Sync)
        {
            using var prefs = Preferences(context);
            return LoadUnlocked(context, prefs).Servers;
        }
    }

    private static RelayServerDocument LoadUnlocked(Context context, ISharedPreferences prefs)
    {
        string? json = prefs.GetString(KeyServers, null);
        if (json is not null)
        {
            try { return RelayServerDocument.Read(json); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { }
        }
        var migrated = new RelayServerDocument(RelayServerDocument.CurrentFormat, Migrate(context, json));
        Persist(prefs, migrated.Servers);
        return migrated;
    }

    public static void Remember(Context context, DeviceDirectorySettings server, bool verifiedEdit = false)
    {
        if (!DeviceDirectoryCatalog.IsValid(server)) throw new InvalidDataException("Invalid Relay server.");
        lock (Sync)
        {
            using var prefs = Preferences(context);
            var current = LoadUnlocked(context, prefs);
            var next = verifiedEdit ? current.ApplyVerifiedSettings(server) : RelayServerDocument.Merge(current, [server]);
            Persist(prefs, next.Servers);
            var saved = next.Servers.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server));
            if (saved is not null) ConnectionStore.UpdateServerDirectory(context, saved);
        }
    }

    public static bool Remove(Context context, DeviceDirectorySettings server)
    {
        if (ConnectionStore.Load(context).Any(entry =>
                entry.Relay is { } relay && DeviceDirectoryCatalog.Same(relay.Directory, server) ||
                entry.AdditionalDirectoryAliases?.Any(alias => DeviceDirectoryCatalog.Same(alias.Directory, server)) == true))
            return false;
        lock (Sync)
        {
            using var prefs = Preferences(context);
            var current = LoadUnlocked(context, prefs);
            Persist(prefs, current.Servers.Where(item => !DeviceDirectoryCatalog.Same(item, server)).ToList());
            return true;
        }
    }

    private static List<DeviceDirectorySettings> Migrate(Context context, string? storedJson)
    {
        var legacy = new List<DeviceDirectorySettings?>();
        using (var prefs = context.GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private))
        {
            if (DeviceDirectorySettings.Parse(prefs?.GetString("origin", "") ?? "",
                    prefs?.GetString("server_id", "") ?? "") is { } current)
            {
                string? pin = prefs?.GetString("certificate_sha256", null);
                legacy.Add(DeviceDirectoryProtocol.IsHash(pin) ? current with { CertificateSha256 = pin } : current);
            }
        }
        foreach (var entry in ConnectionStore.Load(context))
        {
            if (entry.Relay is { } relay) legacy.Add(relay.Directory);
            if (entry.AdditionalDirectoryAliases is not null)
                legacy.AddRange(entry.AdditionalDirectoryAliases.Select(alias => alias.Directory));
        }
        var stored = new List<DeviceDirectorySettings>();
        if (storedJson is not null)
        {
            try { stored.AddRange(RelayServerDocument.Read(storedJson).Servers); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { }
        }
        return DeviceDirectoryCatalog.Merge(stored.Cast<DeviceDirectorySettings?>().Concat(legacy))
            .Take(RelayServerDocument.MaximumServers).ToList();
    }

    private static ISharedPreferences Preferences(Context context) =>
        context.GetSharedPreferences(PrefsName, FileCreationMode.Private) ??
        throw new IOException("Relay server settings are unavailable.");

    private static void Persist(ISharedPreferences prefs, List<DeviceDirectorySettings> servers)
    {
        using var editor = prefs.Edit();
        editor?.PutString(KeyServers, new RelayServerDocument(RelayServerDocument.CurrentFormat, servers).Write());
        if (editor is null || !editor.Commit())
            throw new IOException("Could not save the Relay server list.");
    }
}
