using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Mobile;

internal static class RelayServerDocumentChecks
{
    public static void Run()
    {
        var first = new DeviceDirectorySettings(new Uri("https://relay.example/"), Guid.NewGuid());
        var pinned = first with { CertificateSha256 = new('A', 64), UseSystemProxy = false };
        var other = new DeviceDirectorySettings(first.Origin, Guid.NewGuid());
        var document = RelayServerDocument.Merge(new RelayServerDocument(RelayServerDocument.CurrentFormat, [first]),
            [pinned, other, null]);
        Check(document.Servers.Count == 2 && document.Servers[0] ==
              (first with { CertificateSha256 = new('A', 64) }) && document.Servers[0].UseSystemProxy &&
              document.Servers[1] == other,
            "Relay server catalog deduplicates identity and retains certificate pins");
        var restored = RelayServerDocument.Read(document.Write());
        Check(restored.Servers.SequenceEqual(document.Servers), "Relay server catalog round-trips");
        var edit = pinned with { DisplayName = "Office Relay", CertificateSha256 = null };
        var edited = RelayServerDocument.Read(restored.ApplyVerifiedSettings(edit).Write());
        Check(edited.Servers[0] == (edit with { CertificateSha256 = pinned.CertificateSha256 }) &&
              edited.Servers[1] == other,
            "An explicit saved edit replaces proxy and name, retains a trusted pin and leaves other Relays unchanged");
        var replacedPin = edit with { CertificateSha256 = new('B', 64) };
        Check(edited.ApplyVerifiedSettings(replacedPin).Servers[0] == replacedPin,
            "An explicitly verified replacement pin supersedes the previous pin");
        Check(RelayServerDocument.Read(null).Servers.Count == 0, "Missing Relay server catalog starts empty");
        Reject(() => RelayServerDocument.Read("""{"Format":2,"Servers":[]}"""), "Unsupported Relay server catalog version accepted");
        Reject(() => new RelayServerDocument(RelayServerDocument.CurrentFormat, [first, first]).Write(),
            "Duplicate Relay server identity accepted");
        Reject(() => new RelayServerDocument(RelayServerDocument.CurrentFormat,
                [first with { Origin = new Uri("http://relay.example/") }]).Write(),
            "Insecure Relay server origin accepted");
        Console.WriteLine("PASS Android Relay server catalog migration contracts");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }
}
