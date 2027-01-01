using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// Only explicitly remembered, confirmed endpoints belong in this library.
// The Windows viewer's device database and credential targets remain untouched.
internal sealed class DesktopLibrary(string directory)
{
    private readonly SavedComputerStore _store = new(Path.Combine(directory, "devices.json"));

    internal SavedComputer[] Load() => (_store.Load()?.Entries ?? [])
        .OrderByDescending(item => item.Favorite)
        .ThenByDescending(item => item.LastConnectedAt).ToArray();

    internal static bool Matches(SavedComputer item, ConnectionEndpoint endpoint, DeviceRelayTarget? relay) =>
        relay is null ? item.Relay is null && item.Endpoint == endpoint :
        item.Relay is { } known && known.Directory.Origin == relay.Directory.Origin &&
            known.Directory.ServerId == relay.Directory.ServerId && known.DeviceId == relay.DeviceId;

    internal void Remember(ConnectionEndpoint endpoint, string user, string pin, SavedComputer? previous,
        DeviceRelayTarget? relay = null, Guid? enrollment = null)
    {
        if (!DeviceDirectoryProtocol.IsHash(pin) || relay is not null && !relay.MatchesFingerprint(pin))
            throw new IOException("Invalid or mismatched host fingerprint");
        _store.Update(current =>
        {
            current ??= new(SavedComputerStore.CurrentFormat, []);
            var entry = current.Entries.SingleOrDefault(item => Matches(item, endpoint, relay));
            if (entry?.Id != previous?.Id || entry?.VerifiedHostFingerprint != previous?.VerifiedHostFingerprint ||
                entry?.VerifiedHostFingerprint is { } saved && saved != pin)
                throw new IOException("Host trust changed during connection");
            var now = DateTimeOffset.UtcNow;
            entry ??= new SavedComputer(enrollment ?? Guid.NewGuid(), endpoint.Address[..Math.Min(endpoint.Address.Length, 96)],
                relay is null ? endpoint : null, relay, user, ViewerPreferences.OfficeDefaults, null, false, now);
            entry = entry with { LastConnectedAt = now, UserName = user, VerifiedHostFingerprint = pin };
            return current with { Entries = [entry, .. current.Entries.Where(item => item.Id != entry.Id)] };
        });
    }

    internal void Forget(SavedComputer selected)
    {
        _store.Update(current =>
        {
            if (current is null || !current.Entries.Any(item => item.Id == selected.Id &&
                item.VerifiedHostFingerprint == selected.VerifiedHostFingerprint))
                throw new IOException("Host trust changed before removal");
            return current with { Entries = current.Entries.Where(item => item.Id != selected.Id).ToArray() };
        }, replaceBackup: true);
        WindowsDeviceKey.ForgetDesktopHost(selected.Id);
    }
}
