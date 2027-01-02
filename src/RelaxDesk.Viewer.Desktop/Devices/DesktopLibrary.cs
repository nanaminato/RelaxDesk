using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// Only explicitly remembered, confirmed endpoints belong in this library.
// The Windows viewer's device database and credential targets remain untouched.
internal sealed partial class DesktopLibrary(string directory)
{
    internal Action<Guid> ForgetDirectPath { get; init; } = id => Core.Transport.ApprovedDirectPathCache.Desktop.Forget(id);

    internal DiagnosticLogSetting Logging { get; } = new(Path.Combine(directory, "diagnostic-logging"));
    internal string LogPath { get; } = Path.Combine(directory, "logs", "viewer.log");

    private readonly SavedComputerStore _store = new(Path.Combine(directory, "devices.json"));

    // The interprocess file lock fails immediately on contention. Coordinate
    // short writes by different windows and preview callbacks in this viewer.
    private static readonly Lock WriteGate = new();

    private SavedComputers Update(Func<SavedComputers?, SavedComputers> change, bool replaceBackup = false)
    {
        lock (WriteGate) return _store.Update(change, replaceBackup);
    }

    // Manager and child windows share one library. Unverified credentials
    // never enter the profile, backup or Windows vault.
    private readonly Dictionary<Guid, (SavedComputer Owner, string Password)> _pending = [];

    internal void StagePassword(SavedComputer owner, string password)
    {
        lock (WriteGate)
        {
            if (owner.VerifiedHostFingerprint is not null || owner.CredentialId.HasValue ||
                !PasswordVerifier.ValidUserName(owner.UserName) || !PasswordVerifier.ValidPasswordLength(password.Length) ||
                !SameLogin(Load().SingleOrDefault(entry => entry.Id == owner.Id), owner))
                throw new IOException("Invalid or stale pending login");
            _pending[owner.Id] = (owner, password);
        }
    }

    internal string? PendingPassword(SavedComputer? current, SavedComputer? selected, string user)
    {
        lock (WriteGate)
        {
            if (current is null || !SameLogin(current, selected) || current.UserName != user ||
                !_pending.TryGetValue(current.Id, out var item) || !SameLogin(current, item.Owner) ||
                current.Relay?.HostFingerprint != item.Owner.Relay?.HostFingerprint) return null;
            return item.Password;
        }
    }

    internal bool HasPassword(SavedComputer entry) => entry.CredentialId.HasValue ||
        PendingPassword(entry, entry, entry.UserName) is not null;

    private void ClearPending(Guid id)
    {
        lock (WriteGate) _pending.Remove(id);
    }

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

    internal Guid? SetPassword(SavedComputer selected, string? password)
    {
        if (selected.VerifiedHostFingerprint is null)
        {
            if (password is not null) throw new IOException("Host has not been verified");
            ClearPending(selected.Id);
            return null;
        }
        Guid? next = password is null ? null : Guid.NewGuid();
        if (next is Guid id) _vault.Save(Target(selected, id), selected.UserName, password!);
        try
        {
            Update(current =>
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
        return next;
    }

    private void RemovePassword(SavedComputer entry)
    {
        if (entry.CredentialId is Guid previous) _vault.Delete(Target(entry, previous));
    }

    private readonly string _appearance = Path.Combine(directory, "appearance.txt");

    internal AppearanceTheme ReadAppearance()
    {
        try
        {
            SavedComputerStore.Guard(_appearance);
            if (File.Exists(_appearance) && new FileInfo(_appearance).Length <= 32 &&
                Enum.TryParse<AppearanceTheme>(File.ReadAllText(_appearance), out var theme) && Enum.IsDefined(theme)) return theme;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        return AppearanceTheme.Light;
    }

    internal void SaveAppearance(AppearanceTheme theme)
    {
        SavedComputerStore.Guard(_appearance);
        Directory.CreateDirectory(Path.GetDirectoryName(_appearance)!);
        File.WriteAllText(_appearance, theme.ToString());
    }

    internal static string WpfFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences", "devices.json");

    internal static SavedComputer[] WpfDrafts() =>
        (new SavedComputerStore(WpfFile).ReadOnlySnapshot()?.Entries ?? []).Select(source => source with
        {
            Id = Guid.NewGuid(), CredentialId = null, VerifiedHostFingerprint = null,
            PreferredDisplay = null, AdditionalDirectoryAliases = null, LastConnectedAt = null, LegacyHistoryOrder = null,
            Preferences = source.Preferences with { LoginNames = [] }
        }).ToArray();

    internal DeviceDirectorySettings[] Directories() =>
        _store.Load() is { } data ? SavedDirectories.MergeDirectories(data) : [];

    internal void RememberDirectory(DeviceDirectorySettings server, DeviceDirectorySettings? expected = null) =>
        Update(current =>
        {
            current ??= new(SavedComputerStore.CurrentFormat, []);
            var servers = SavedDirectories.MergeDirectories(current);
            var found = servers.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server));
            if (found != expected || found is null && servers.Length >= 100)
                throw new IOException("Relay directory changed or limit reached");
            return SavedDirectories.RememberDirectory(current, server);
        });

    internal void ForgetDirectory(DeviceDirectorySettings server) => Update(current =>
    {
        if (current is null || !SavedDirectories.MergeDirectories(current).Contains(server))
            throw new IOException("Relay directory changed");
        return SavedDirectories.ForgetDirectory(current, server);
    });

    internal int ClipboardLimit => ClipboardFiles.NormalizeMaximumEntries(_store.Load()?.ClipboardFileLimit ?? ClipboardFiles.DefaultMaximumEntries);

    internal void SetClipboardLimit(int value) => Update(current =>
    {
        current ??= new(SavedComputerStore.CurrentFormat, []);
        int limit = ClipboardFiles.NormalizeMaximumEntries(value);
        return current with
        {
            ClipboardFileLimit = limit,
            Entries = current.Entries.Select(entry => entry with
            {
                Preferences = entry.Preferences with { ClipboardFileLimit = limit }
            }).ToArray()
        };
    });

    private static ViewerPreferences ApplyLimit(SavedComputers data, ViewerPreferences preferences) =>
        data.ClipboardFileLimit is int limit
            ? preferences with { ClipboardFileLimit = ClipboardFiles.NormalizeMaximumEntries(limit) }
            : preferences;

    internal bool ListView => _store.Load()?.ListView == true;

    internal void ToggleList() => Update(current =>
    {
        current ??= new(SavedComputerStore.CurrentFormat, []);
        return current with { ListView = !current.ListView };
    });

    internal void Import(ComputerConnectionFile file, string fingerprint) => Update(current =>
    {
        current ??= new(SavedComputerStore.CurrentFormat, []);
        var directories = (current.DirectoryServers ?? []).Concat(current.Entries
            .Where(item => item.Relay is not null).Select(item => item.Relay!.Directory)).ToArray();
        var entry = file.CreateComputer(fingerprint, directories);
        entry = entry with { Preferences = ApplyLimit(current, entry.Preferences) };
        if (current.Entries.Any(item => item.TrustKey == entry.TrustKey))
            throw new InvalidDataException("Duplicate saved computer");
        return current with { Entries = [entry, .. current.Entries] };
    });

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
        var result = Update(current =>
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
                relay is null ? endpoint : null, relay, user, ApplyLimit(current, ViewerPreferences.OfficeDefaults), null, false, now);
            entry = entry with { LastConnectedAt = now, UserName = user, VerifiedHostFingerprint = pin };
            return current with { Entries = [entry, .. current.Entries.Where(item => item.Id != entry.Id)] };
        });
        if (previous is not null) ClearPending(previous.Id);
        return result.Entries.Single(e => Matches(e, endpoint, relay));
    }

    private static bool SamePreferences(ViewerPreferences current, ViewerPreferences previous) =>
        current with { LoginNames = previous.LoginNames } == previous && current.LoginNames.SequenceEqual(previous.LoginNames);

    internal SavedComputer SaveProfile(SavedComputer? previous, SavedComputer edited, bool resetTrust = false, bool forgetPassword = false)
    {
        if (resetTrust && previous is null) throw new InvalidDataException("Missing previous profile");
        Guid id = resetTrust ? Guid.NewGuid() : edited.Id;
        var result = Update(current =>
        {
            current ??= new(SavedComputerStore.CurrentFormat, []);
            var existing = current.Entries.SingleOrDefault(item => item.Id == edited.Id);
            if (previous is null ? existing is not null :
                existing is null || previous.Id != edited.Id || !resetTrust && existing.TrustKey != edited.TrustKey ||
                existing.Endpoint != previous.Endpoint || !resetTrust && existing.Relay?.HostFingerprint != edited.Relay?.HostFingerprint ||
                existing.Name != previous.Name || !SamePreferences(existing.Preferences, previous.Preferences) ||
                existing.PathPreference != previous.PathPreference || existing.AddressPreference != previous.AddressPreference ||
                existing.RequiredDirectEndpoint != previous.RequiredDirectEndpoint ||
                !(existing.AdditionalEndpoints ?? []).SequenceEqual(previous.AdditionalEndpoints ?? []) ||
                !(existing.AdditionalDirectoryAliases ?? []).SequenceEqual(previous.AdditionalDirectoryAliases ?? []) ||
                !SameLogin(existing, previous) || !resetTrust && !forgetPassword && existing.CredentialId.HasValue && existing.UserName != edited.UserName)
                throw new IOException("Saved configuration changed or identity mismatch");
            if (current.Entries.Any(item => item.Id != edited.Id && item.TrustKey == edited.TrustKey))
                throw new InvalidDataException("Duplicate saved computer");
            if (resetTrust)
            {
                DeleteWallpaper(edited.Id);
                existing = null;
            }
            var entry = existing ?? new SavedComputer(id, edited.Name, edited.Endpoint, edited.Relay,
                edited.UserName, edited.Preferences, null, previous?.Favorite ?? false, DateTimeOffset.UtcNow);
            entry = entry with
            {
                CredentialId = forgetPassword ? null : entry.CredentialId,
                Name = edited.Name, UserName = edited.UserName, Preferences = ApplyLimit(current, edited.Preferences), Endpoint = edited.Endpoint,
                PathPreference = edited.PathPreference, AddressPreference = edited.AddressPreference,
                AdditionalDirectoryAliases = resetTrust ? null : edited.AdditionalDirectoryAliases,
                AdditionalEndpoints = edited.AdditionalEndpoints, RequiredDirectEndpoint = edited.RequiredDirectEndpoint
            };
            return current with { Entries = [entry, .. current.Entries.Where(item => item.Id != edited.Id)] };
        }, replaceBackup: resetTrust || forgetPassword);
        if (previous is not null && (resetTrust || forgetPassword || previous.UserName != edited.UserName))
            ClearPending(previous.Id);
        if (resetTrust)
        {
            ForgetDirectPath(previous!.Id);
            try { RemovePassword(previous); }
            finally { WindowsDeviceKey.ForgetDesktopHost(previous!.Id); }
        }
        else if (forgetPassword && previous is not null) RemovePassword(previous);
        return result.Entries.Single(item => item.Id == id);
    }

    internal SavedComputer SaveVideo(SavedComputer selected, int index, int network, bool gpu)
    {
        var preferences = DesktopVideoOptions.Select(selected.Preferences, index) with
        {
            Network = network, Gpu = gpu, DecodeMode = gpu ? VideoDecodeMode.Auto : VideoDecodeMode.Software
        };
        return SaveProfile(selected, selected with { Preferences = preferences });
    }

    internal void UpdateLabel(SavedComputer selected, string name, bool favorite)
    {
        name = name.Trim();
        if (name.Length is 0 or > 96 || name.Any(char.IsControl))
            throw new InvalidDataException("Invalid computer name");
        Update(current =>
        {
            var entry = current?.Entries.SingleOrDefault(item => item.Id == selected.Id);
            if (entry is null || !SameLogin(entry, selected) || entry.Name != selected.Name || entry.Favorite != selected.Favorite)
                throw new IOException("Device changed before editing");
            var updated = entry with { Name = name, Favorite = favorite };
            return current! with { Entries = current.Entries.Select(item => item.Id == entry.Id ? updated : item).ToArray() };
        });
    }

    internal SavedComputer RememberDisplay(SavedComputer selected, string identity)
    {
        var updated = Update(current =>
        {
            var entry = current?.Entries.SingleOrDefault(item => item.Id == selected.Id);
            if (entry?.VerifiedHostFingerprint is null || !SameLogin(entry, selected) ||
                selected.PreferredDisplay != entry.PreferredDisplay)
                throw new IOException("Display owner or preference changed");
            return current! with
            {
                Entries = current.Entries.Select(item => item.Id == entry.Id
                    ? item with { PreferredDisplay = identity } : item).ToArray()
            };
        });
        return updated.Entries.Single(item => item.Id == selected.Id);
    }

    internal void Forget(SavedComputer selected)
    {
        Update(current =>
        {
            if (current is null || !SameLogin(current.Entries.SingleOrDefault(e => e.Id == selected.Id), selected))
                throw new IOException("Host trust changed before removal");
            DeleteWallpaper(selected.Id);
            return current with { Entries = current.Entries.Where(item => item.Id != selected.Id).ToArray() };
        }, replaceBackup: true);
        ClearPending(selected.Id);
        ForgetDirectPath(selected.Id);
        try { RemovePassword(selected); }
        finally { WindowsDeviceKey.ForgetDesktopHost(selected.Id); }
    }
}
