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

    private static void ExpectConflict(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Stale device update was accepted");
    }
}
