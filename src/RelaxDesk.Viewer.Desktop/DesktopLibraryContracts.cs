using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;
using System.Security.Cryptography;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal static class DesktopLibraryContracts
{
    internal static int Run()
    {
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Desktop-");
        try
        {
            var first = new DesktopLibrary(root.FullName);
            var second = new DesktopLibrary(root.FullName);
            var endpoint = ConnectionHistory.Endpoint("192.0.2.1", 48200);
            string pin = new('A', 64);
            VerifyIdentity(first, endpoint, pin);
            VerifyCredentials(root, first, second, endpoint, pin);
            VerifyWallpapers(first, second, endpoint, pin);
            first.Remember(endpoint, "viewer", pin, null);
            var existing = second.Load().Single();
            if (existing.VerifiedHostFingerprint != pin || existing.CredentialId is not null)
                throw new InvalidDataException("Unexpected stored identity");
            ExpectConflict(() => first.Remember(endpoint, "viewer", new string('B', 64), existing));
            ExpectConflict(() => first.Remember(endpoint, "viewer", pin, null));
            first.UpdateLabel(existing, "  \u5de5\u4f5c\u7535\u8111  ", true);
            ExpectConflict(() => second.UpdateLabel(existing, "stale", false));
            var changed = second.Load().Single();
            if (!changed.Favorite || changed.Name != "\u5de5\u4f5c\u7535\u8111" || changed.VerifiedHostFingerprint != pin ||
                changed.Endpoint != existing.Endpoint || changed.Id != existing.Id)
                throw new IOException("Device edit changed identity or failed to persist");
            second.UpdateLabel(changed, changed.Name, false);
            if (first.Load().Single().Favorite) throw new IOException("Favorite not removed");
            Console.WriteLine("PASS rename, favorite and concurrent edit protection");
            var original = first.Load().Single();
            var low = first.SaveVideo(original, 2, 1, true);
            ExpectConflict(() => second.SaveVideo(original, 0, 2, false));
            if (low.Preferences is not { FramesPerSecond: 15, Bitrate: 2_000_000, VideoMaximumHeight: 720,
                AutomaticVideoQuality: true, Network: 1, Gpu: true } || low.Name != original.Name)
                throw new IOException("Lost low-bandwidth preference or device name");
            foreach (var index in Enumerable.Range(0, DesktopVideoOptions.Labels().Length))
            {
                var selected = DesktopVideoOptions.Select(low.Preferences, index);
                selected.Validate();
                if (DesktopVideoOptions.Index(selected) != index || !DesktopVideoOptions.Profile(selected).IsValid)
                    throw new IOException("Preset did not round trip");
            }
            var compat = second.SaveVideo(low, 3, 2, false);
            if (first.Load().Single().Preferences is not { Network: 2, Gpu: false, VideoMaximumHeight: 1080,
                EncoderPreference: VideoEncoderPreference.SoftwareOnly })
                throw new IOException("Lost compatibility settings");
            Console.WriteLine("PASS device network, display and quality persistence, stale preference rejection");
            VerifyDisplay(first, second, compat);
            first.Forget(compat);
            ExpectConflict(() => second.RememberDisplay(compat, "all"));
            ExpectConflict(() => second.SaveVideo(compat, 0, 0, true));
            ExpectConflict(() => second.Remember(endpoint, "viewer", pin, existing));
            if (second.Load().Length != 0) throw new InvalidDataException("Revoked entry returned");
            first.Remember(endpoint, "viewer", new string('B', 64), null);
            ExpectConflict(() => second.Forget(existing));
            if (first.Load().Single().Id == existing.Id) throw new InvalidDataException("Identity was reused");
            ExpectConflict(() => first.Remember(endpoint, "viewer", "short", null));
            var directory = new DeviceDirectorySettings(new Uri("https://relay.example.org"), Guid.NewGuid());
            var route = new DeviceRelayTarget(directory, "123456789", pin);
            first.Remember(endpoint, "viewer", pin, null, route);
            var other = route with { Directory = directory with { ServerId = Guid.NewGuid() }, HostFingerprint = new string('C', 64) };
            ExpectConflict(() => second.Remember(endpoint, "viewer", pin, null, other));
            second.Remember(endpoint, "viewer", other.HostFingerprint, null, other);
            var saved = first.Load();
            if (saved.Length != 3 || saved.Single(item => DesktopLibrary.Matches(item, endpoint, route)).VerifiedHostFingerprint != pin)
                throw new InvalidDataException("Relay identities overlapped");
            var pinned = directory with { CertificateSha256 = new string('D', 64), UseSystemProxy = false, DisplayName = "Main" };
            first.RememberDirectory(pinned, directory);
            ExpectConflict(() => second.RememberDirectory(directory, directory));
            second.RememberDirectory(pinned with { CertificateSha256 = null, DisplayName = "Renamed" }, pinned);
            var updated = first.Directories().Single(item => item.ServerId == pinned.ServerId);
            if (updated.CertificateSha256 != pinned.CertificateSha256 || updated.UseSystemProxy ||
                updated.DisplayName != "Renamed" || first.Load().Single(item => item.Relay?.DeviceId == route.DeviceId &&
                    item.Relay.Directory.ServerId == directory.ServerId).Relay?.Directory != updated)
                throw new IOException("Relay settings or certificate not propagated");
            try
            {
                second.ForgetDirectory(updated);
                throw new IOException("Removed a server used by a saved profile");
            }
            catch (InvalidDataException) { }
            var unused = directory with { ServerId = Guid.NewGuid() };
            first.RememberDirectory(unused);
            second.ForgetDirectory(unused);
            if (first.Directories().Length != 2) throw new IOException("Wrong server removed");
            Console.WriteLine("PASS Relay catalog, pinned proxy propagation, stale edits and removal guard");
            Console.WriteLine("PASS independent desktop library, fingerprint change, revocation and stale writers");
            return 0;
        }
        finally { root.Delete(recursive: true); }
    }

    internal static byte[] WallpaperSample(int width = 96)
    {
        using var bitmap = new SkiaSharp.SKBitmap(width, 54);
        bitmap.Erase(SkiaSharp.SKColors.SteelBlue);
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 82);
        return data.ToArray();
    }

    private static void VerifyWallpapers(DesktopLibrary first, DesktopLibrary second, ConnectionEndpoint endpoint, string pin)
    {
        var saved = first.Remember(endpoint, "viewer", pin, null);
        byte[] jpeg = WallpaperSample();
        string digest = Convert.ToHexString(SHA256.HashData(jpeg));
        bool Save() => second.SaveWallpaper(saved.Id, pin, jpeg, digest);
        if (first.WallpapersEnabled || Save()) throw new IOException("Wallpaper storage requires opt-in");
        first.SetWallpapers(true);
        var wide = WallpaperSample(481);
        if (second.SaveWallpaper(saved.Id, pin, wide, Convert.ToHexString(SHA256.HashData(wide))) ||
            second.SaveWallpaper(saved.Id, pin, jpeg, new string('0', 64)) ||
            second.SaveWallpaper(saved.Id, new string('C', 64), jpeg, digest) ||
            !Save() || first.ReadWallpaper(saved.Id)?.SequenceEqual(jpeg) != true)
            throw new IOException("Unexpected wallpaper bounds, hash or identity check");
        first.SetWallpapers(false);
        if (first.ReadWallpaper(saved.Id) is not null || Save()) throw new IOException("Wallpaper retained after opt-out");
        var pixels = new byte[960 * 540 * 4];
        pixels[0] = 123;
        var preview = BitmapThumbnail.Copy(960, 540, pixels);
        pixels[0] = 0;
        if (preview.Width != 480 || preview.Height != 270 || preview.Pixels[0] != 123)
            throw new IOException("Thumbnail was not a bounded independent copy");
        first.SetThumbnailMode(ThumbnailSourceMode.Manual);
        bool Screen(ThumbnailSourceMode mode) => second.SaveDesktop(saved.Id, pin, mode, preview);
        if (Save() || Screen(ThumbnailSourceMode.Automatic) || !Screen(ThumbnailSourceMode.Manual) ||
            first.ReadWallpaper(saved.Id) is null) throw new IOException("Incorrect manual screen permission");
        first.SetThumbnailMode(ThumbnailSourceMode.Automatic);
        if (first.ReadWallpaper(saved.Id) is not null || Screen(ThumbnailSourceMode.Manual) ||
            !Screen(ThumbnailSourceMode.Automatic)) throw new IOException("Old screen source retained");
        first.SetWallpapers(true);
        if (Screen(ThumbnailSourceMode.Automatic) || first.ReadWallpaper(saved.Id) is not null)
            throw new IOException("Late screen writer");
        Console.WriteLine("PASS bitmap thumbnail ownership, source changes and opt-in");
        if (!Save()) throw new IOException("Wallpaper re-enable failed");
        first.Forget(saved);
        if (first.ReadWallpaper(saved.Id) is not null || Save()) throw new IOException("Wallpaper retained after revocation");
        first.SetWallpapers(false);
        Console.WriteLine("PASS wallpaper opt-in, dimensions, digest, cleanup and late writers");
    }

    private static void VerifyDisplay(DesktopLibrary first, DesktopLibrary second, SavedComputer owner)
    {
        string identity = new('B', 64);
        var screen = new DisplayInfo("left", new(-640, 0, 640, 360), 0, 144, 144, false, false, identity);
        var state = new DisplaySessionInfo([screen], ["left", "all"], "all", 1);
        var selection = new DisplaySelection(null);
        selection.Requested(state, "left");
        void Unexpected(string _) => throw new IOException("Unexpected display preference write");
        selection.Presented(state with { Unavailable = true }, Unexpected);
        selection.Presented(state with { Generation = 2, Selected = "left" },
            value => first.RememberDisplay(owner, value));
        var stored = second.Load().Single();
        if (stored.PreferredDisplay != identity) throw new IOException("Physical display identity lost");
        ExpectConflict(() => first.RememberDisplay(owner, "all"));
        ExpectConflict(() => second.RememberDisplay(stored with { VerifiedHostFingerprint = new string('C', 64) }, "all"));
        var renamed = state with { Displays = [screen with { Id = "new" }], Allowed = ["all", "new"] };
        var reconnect = new DisplaySelection(stored.PreferredDisplay);
        if (reconnect.Presented(renamed, Unexpected) != "new" || reconnect.Presented(renamed, Unexpected) != null ||
            DisplayPreference.Resolve(state with { Allowed = ["all"] }, identity) != null ||
            DisplayPreference.Resolve(state with { Unavailable = true }, identity) != null ||
            DisplayPreference.Resolve(state with { Displays = [screen, screen with { Id = "copy" }],
                Allowed = ["left", "copy"] }, identity) != null)
            throw new IOException("Display restoration ignored scope, ambiguity or retry limit");
        selection.Requested(state, "left");
        selection.Presented(state with { Generation = 3 }, Unexpected);
        selection.Presented(state with { Generation = 4, Selected = "left" }, Unexpected);
        selection.Requested(state, "all");
        selection.Presented(state, value => second.RememberDisplay(stored, value));
        if (first.Load().Single().PreferredDisplay != "all") throw new IOException("All-display choice lost");
        Console.WriteLine("PASS remembered display identity, reconnect, scope, ambiguity and stale writes");
    }

    private static void VerifyCredentials(DirectoryInfo root, DesktopLibrary first, DesktopLibrary second,
        ConnectionEndpoint endpoint, string pin)
    {
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string updated = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var record = first.Remember(endpoint, "viewer", pin, null);
        try
        {
            first.SetPassword(record, password);
            var saved = second.Load().Single();
            if (saved.CredentialId is null || second.ReadPassword(saved, saved, "viewer") != password ||
                second.ReadPassword(saved, record, "viewer") is not null ||
                second.ReadPassword(saved, saved, "other") is not null)
                throw new IOException("Credential selection mismatch");
            foreach (var edited in new[]
            {
                saved with { Endpoint = ConnectionHistory.Endpoint("192.0.2.2", 48200) },
                saved with { VerifiedHostFingerprint = new string('B', 64) },
                saved with { Id = Guid.NewGuid() }
            })
                if (second.ReadPassword(edited, edited, "viewer") is not null)
                    throw new IOException("Saved password crossed a trust boundary");
            ExpectConflict(() => first.SetPassword(record, updated));
            ExpectConflict(() => first.Forget(record));
            ExpectConflict(() => first.Remember(endpoint, "viewer", pin, record));
            second.SetPassword(saved, updated);
            var changed = first.Load().Single();
            if (first.ReadPassword(saved, saved, "viewer") is not null ||
                first.ReadPassword(changed, changed, "viewer") != updated)
                throw new IOException("Password rotation failed");
            first.SetPassword(changed, null);
            if (first.ReadPassword(changed, changed, "viewer") is not null ||
                second.Load().Single().CredentialId is not null) throw new IOException("Credential removal failed");
            first.SetPassword(second.Load().Single(), password);
            var withPassword = second.Load().Single();
            ExpectConflict(() => first.SaveProfile(saved, saved, forgetPassword: true));
            var retained = first.SaveProfile(withPassword, withPassword with { Name = "Updated" });
            if (second.ReadPassword(retained, retained, "viewer") != password)
                throw new IOException("Profile edit lost credential");
            var switched = first.SaveProfile(retained, retained with { UserName = "other" }, forgetPassword: true);
            if (switched.CredentialId.HasValue || second.ReadPassword(retained, retained, "viewer") is not null)
                throw new IOException("Account switch retained credential");
            first.SetPassword(switched, updated);
            var replaced = second.Load().Single();
            var cleared = first.SaveProfile(replaced, replaced, forgetPassword: true);
            if (cleared.CredentialId.HasValue || second.ReadPassword(replaced, replaced, "other") is not null)
                throw new IOException("Unchecked remember retained credential");
            first.SetPassword(first.SaveProfile(cleared, cleared with { UserName = "viewer" }), password);
            Console.WriteLine("PASS editor credential retention, opt-out, account switch and stale write protection");
            var last = second.Load().Single();
            first.Forget(last);
            if (second.ReadPassword(last, last, "viewer") is not null) throw new IOException("Credential retained after removal");
            foreach (var file in root.GetFiles("devices.json*"))
            {
                string text = File.ReadAllText(file.FullName);
                if (text.Contains(password) || text.Contains(updated)) throw new IOException("Password in device file");
            }
            Console.WriteLine("PASS Windows credential isolation, stale writes, rotation, removal and JSON inspection");
        }
        finally
        {
            if (first.Load().SingleOrDefault() is { } remaining) first.Forget(remaining);
        }
    }

    private static void VerifyIdentity(DesktopLibrary library, ConnectionEndpoint endpoint, string pin)
    {
        static byte[] Public(DesktopIdentity identity)
        {
            using var signer = identity.Open();
            return signer.ExportSubjectPublicKeyInfo();
        }

        using var temporary = new DesktopIdentity(null, false);
        using var other = new DesktopIdentity(null, false);
        if (temporary.Id is not null || Public(temporary).SequenceEqual(Public(other)) ||
            !Public(temporary).SequenceEqual(Public(temporary)))
            throw new IOException("Unexpected temporary identity lifetime");

        string RecordName(DesktopIdentity identity)
        {
            using var signer = (ECDsaCng)identity.Open();
            if (signer.Key.ExportPolicy != CngExportPolicies.None) throw new IOException("Exportable identity");
            return signer.Key.KeyName ?? throw new IOException("Missing enrollment");
        }

        string abandoned;
        using (var pending = new DesktopIdentity(null, true)) abandoned = RecordName(pending);
        if (CngKey.Exists(abandoned)) throw new IOException("Cancelled enrollment retained a key");

        Guid? id = null;
        try
        {
            byte[] first;
            string name;
            using (var identity = new DesktopIdentity(null, true))
            {
                id = identity.Id;
                name = RecordName(identity);
                first = Public(identity);
                library.Remember(endpoint, "viewer", pin, null, enrollment: id);
                identity.Committed();
            }
            var saved = library.Load().Single();
            using (var reopened = new DesktopIdentity(saved, true))
                if (!first.SequenceEqual(Public(reopened))) throw new IOException("Device key changed");
            library.Forget(saved);
            if (CngKey.Exists(name)) throw new IOException("Forgotten device retained a key");
        }
        finally { if (id.HasValue) WindowsDeviceKey.ForgetDesktopHost(id.Value); }

        var recovery = new ViewerRecovery();
        foreach (var reason in new[] { SessionEndReason.ReplacedByViewer, SessionEndReason.ExternalRdpTookOver })
            if (recovery.Evaluate(new RemoteSessionEndedException(reason), true, true).Allowed)
                throw new IOException("Automatic recovery after takeover");
        Console.WriteLine("PASS temporary, cancelled and persistent CNG identities, removal and takeover recovery gate");
    }

    private static void ExpectConflict(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Stale device update was accepted");
    }
}
