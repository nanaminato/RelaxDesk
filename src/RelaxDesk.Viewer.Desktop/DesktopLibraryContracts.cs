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
            first.Remember(endpoint, "viewer", pin, null);
            var existing = second.Load().Single();
            if (existing.VerifiedHostFingerprint != pin || existing.CredentialId is not null)
                throw new InvalidDataException("Unexpected stored identity");
            ExpectConflict(() => first.Remember(endpoint, "viewer", new string('B', 64), existing));
            ExpectConflict(() => first.Remember(endpoint, "viewer", pin, null));
            first.Forget(existing);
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
            Console.WriteLine("PASS independent desktop library, fingerprint change, revocation and stale writers");
            return 0;
        }
        finally { root.Delete(recursive: true); }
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
