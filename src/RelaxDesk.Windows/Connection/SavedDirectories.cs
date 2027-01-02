using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Windows.Connection;

public static class SavedDirectories
{
    public static DeviceDirectorySettings[] MergeDirectories(SavedComputers collection,
        DeviceDirectorySettings? legacy = null) =>
        DeviceDirectoryCatalog.Merge((collection.DirectoryServers ?? []).Cast<DeviceDirectorySettings?>()
            .Concat(collection.Entries.SelectMany(entry =>
                (entry.Relay is { } relay ? new[] { relay.Directory } : []).Concat(
                    entry.AdditionalDirectoryAliases?.Select(alias => alias.Directory) ?? [])))
            .Concat(legacy is null ? [] : [legacy]))
            .Take(100).ToArray();

    public static bool DirectoryInUse(SavedComputers collection, DeviceDirectorySettings server) =>
        collection.Entries.Any(entry =>
            entry.Relay is { } relay && DeviceDirectoryCatalog.Same(relay.Directory, server) ||
            entry.AdditionalDirectoryAliases?.Any(alias => DeviceDirectoryCatalog.Same(alias.Directory, server)) == true);

    public static SavedComputers RememberDirectory(SavedComputers current, DeviceDirectorySettings server)
    {
        if (!DeviceDirectoryCatalog.IsValid(server)) throw new InvalidDataException("Invalid directory server");
        var previous = MergeDirectories(current).FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server));
        if (previous?.CertificateSha256 is not null && server.CertificateSha256 is null)
            server = server with { CertificateSha256 = previous.CertificateSha256 };
        DeviceRelayTarget UpdateProxy(DeviceRelayTarget alias) =>
            alias.Directory.Origin == server.Origin && alias.Directory.ServerId == server.ServerId
                ? alias with
                {
                    Directory = alias.Directory with
                    {
                        UseSystemProxy = server.UseSystemProxy,
                        DisplayName = server.DisplayName,
                        CertificateSha256 = server.CertificateSha256 ?? alias.Directory.CertificateSha256
                    }
                }
                : alias;
        return current with
        {
            Entries = current.Entries.Select(entry => entry with
            {
                Relay = entry.Relay is { } relay ? UpdateProxy(relay) : null,
                AdditionalDirectoryAliases = entry.AdditionalDirectoryAliases?.Select(UpdateProxy).ToArray()
            }).ToArray(),
            DirectoryServers = DeviceDirectoryCatalog.Merge(new DeviceDirectorySettings?[] { server }
                .Concat(MergeDirectories(current))).Take(100).ToArray()
        };
    }

    public static SavedComputers ForgetDirectory(SavedComputers current, DeviceDirectorySettings server)
    {
        if (DirectoryInUse(current, server)) throw new InvalidDataException("Directory server is still used");
        return current with
        {
            DirectoryServers = (current.DirectoryServers ?? [])
                .Where(item => !DeviceDirectoryCatalog.Same(item, server)).ToArray()
        };
    }
}
