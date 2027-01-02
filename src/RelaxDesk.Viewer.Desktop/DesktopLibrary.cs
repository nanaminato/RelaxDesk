using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// Only explicitly remembered, confirmed endpoints belong in this library.
// The Windows viewer's device database and credential targets remain untouched.
internal sealed partial class DesktopLibrary(string directory)
{
    private readonly SavedComputerStore _store = new(Path.Combine(directory, "devices.json"));

    private readonly ViewerCredentialStore _vault = new("RelaxDesk.Viewer.Desktop.Password");

    // Do not populate an editable password field. Resolve only the selected
    // record after endpoint, Relay directory, user and pinned identity match.
    private static string Target(SavedComputer entry, Guid credentialId) =>
        $"{entry.Id:N}/{credentialId:N}/{entry.TrustKey}/{entry.VerifiedHostFingerprint}";

    private static bool SameLogin(SavedComputer? current, SavedComputer? selected) =>
        current?.Id == selected?.Id && current?.TrustKey == selected?.TrustKey &&
        current?.VerifiedHostFingerprint == selected?.VerifiedHostFingerprint &&
        current?.UserName == selected?.UserName && current?.CredentialId == selected?.CredentialId;

    internal string? ReadPassword(SavedComputer? current, SavedComputer? selected, string user)
    {
        if (current?.CredentialId is not Guid id || current.VerifiedHostFingerprint is null ||
            !SameLogin(current, selected) || user != current.UserName) return null;
        var secret = _vault.Read(Target(current, id));
        return secret?.UserName == user ? secret.Password : null;
    }

    internal void SetPassword(SavedComputer selected, string? password)
    {
        if (selected.VerifiedHostFingerprint is null) throw new IOException("Host has not been verified");
        Guid? next = password is null ? null : Guid.NewGuid();
        if (next is Guid id) _vault.Save(Target(selected, id), selected.UserName, password!);
        try
        {
            _store.Update(current =>
            {
                if (current is null || !SameLogin(current.Entries.SingleOrDefault(e => e.Id == selected.Id), selected))
                    throw new IOException("Saved login changed");
                return current with
                {
                    Entries = current.Entries.Select(e => e.Id == selected.Id ? e with { CredentialId = next } : e).ToArray()
                };
            }, replaceBackup: true);
        }
        catch
        {
            if (next is Guid pending) _vault.Delete(Target(selected, pending));
            throw;
        }
        RemovePassword(selected);
    }

    private void RemovePassword(SavedComputer entry)
    {
        if (entry.CredentialId is Guid previous) _vault.Delete(Target(entry, previous));
    }

    internal SavedComputer[] Load() => (_store.Load()?.Entries ?? [])
        .OrderByDescending(item => item.Favorite)
        .ThenByDescending(item => item.LastConnectedAt).ToArray();

    internal static bool Matches(SavedComputer item, ConnectionEndpoint endpoint, DeviceRelayTarget? relay) =>
        relay is null ? item.Relay is null && item.Endpoint == endpoint :
        item.Relay is { } known && known.Directory.Origin == relay.Directory.Origin &&
            known.Directory.ServerId == relay.Directory.ServerId && known.DeviceId == relay.DeviceId;

    internal SavedComputer Remember(ConnectionEndpoint endpoint, string user, string pin, SavedComputer? previous,
        DeviceRelayTarget? relay = null, Guid? enrollment = null)
    {
        if (!DeviceDirectoryProtocol.IsHash(pin) || relay is not null && !relay.MatchesFingerprint(pin))
            throw new IOException("Invalid or mismatched host fingerprint");
        var result = _store.Update(current =>
        {
            current ??= new(SavedComputerStore.CurrentFormat, []);
            var entry = current.Entries.SingleOrDefault(item => Matches(item, endpoint, relay));
            if (!SameLogin(entry, previous) ||
                entry?.VerifiedHostFingerprint is { } saved && saved != pin)
                throw new IOException("Host trust changed during connection");
            if (entry?.CredentialId is not null && entry.UserName != user)
                throw new IOException("Remove the saved password before changing accounts");
            var now = DateTimeOffset.UtcNow;
            entry ??= new SavedComputer(enrollment ?? Guid.NewGuid(), endpoint.Address[..Math.Min(endpoint.Address.Length, 96)],
                relay is null ? endpoint : null, relay, user, ViewerPreferences.OfficeDefaults, null, false, now);
            entry = entry with { LastConnectedAt = now, UserName = user, VerifiedHostFingerprint = pin };
            return current with { Entries = [entry, .. current.Entries.Where(item => item.Id != entry.Id)] };
        });
        return result.Entries.Single(e => Matches(e, endpoint, relay));
    }

    internal SavedComputer SaveVideo(SavedComputer selected, int index, int network, bool gpu)
    {
        var result = _store.Update(current =>
        {
            var entry = current?.Entries.SingleOrDefault(item => item.Id == selected.Id);
            if (entry is null || !SameLogin(entry, selected) ||
                entry.Preferences.Network != selected.Preferences.Network ||
                entry.Preferences.Gpu != selected.Preferences.Gpu ||
                DesktopVideoOptions.Index(entry.Preferences) != DesktopVideoOptions.Index(selected.Preferences))
                throw new IOException("Saved video settings changed");
            var preferences = DesktopVideoOptions.Select(entry.Preferences, index) with
            {
                Network = network, Gpu = gpu, DecodeMode = gpu ? VideoDecodeMode.Auto : VideoDecodeMode.Software
            };
            preferences.Validate();
            var updated = entry with { Preferences = preferences };
            return current! with { Entries = current.Entries.Select(item => item.Id == entry.Id ? updated : item).ToArray() };
        });
        return result.Entries.Single(item => item.Id == selected.Id);
    }

    internal void UpdateLabel(SavedComputer selected, string name, bool favorite)
    {
        name = name.Trim();
        if (name.Length is 0 or > 96 || name.Any(char.IsControl))
            throw new InvalidDataException("Invalid computer name");
        _store.Update(current =>
        {
            var entry = current?.Entries.SingleOrDefault(item => item.Id == selected.Id);
            if (entry is null || !SameLogin(entry, selected) || entry.Name != selected.Name || entry.Favorite != selected.Favorite)
                throw new IOException("Device changed before editing");
            var updated = entry with { Name = name, Favorite = favorite };
            return current! with { Entries = current.Entries.Select(item => item.Id == entry.Id ? updated : item).ToArray() };
        });
    }

    internal void Forget(SavedComputer selected)
    {
        _store.Update(current =>
        {
            if (current is null || !SameLogin(current.Entries.SingleOrDefault(e => e.Id == selected.Id), selected))
                throw new IOException("Host trust changed before removal");
            DeleteWallpaper(selected.Id);
            return current with { Entries = current.Entries.Where(item => item.Id != selected.Id).ToArray() };
        }, replaceBackup: true);
        try { RemovePassword(selected); }
        finally { WindowsDeviceKey.ForgetDesktopHost(selected.Id); }
    }
}
