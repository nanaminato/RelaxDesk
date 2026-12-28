using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Mobile;

internal static class SavedHostDocumentChecks
{
    public static void Run()
    {
        string pin = new('A', 64);
        var direct = new SavedHostEntry("Desktop", "pc.example", 48200, pin, "viewer-user", 987);
        var relay = new DeviceRelayTarget(new(new Uri("https://directory.example/"), Guid.NewGuid()),
            "123456789", pin);
        var viaDirectory = new SavedHostEntry("Desktop", relay.DeviceId, 0, pin, "viewer-user", 456)
        {
            Relay = relay,
            StunHost = "stun.example"
        };
        string legacy = JsonSerializer.Serialize(new[] { direct, viaDirectory });
        var migrated = SavedHostDocument.Read(legacy);
        Check(migrated.Format == 2 && migrated.Entries.Count == 2 &&
            migrated.Entries[0].Id != Guid.Empty && migrated.Entries[1].Id != migrated.Entries[0].Id,
            "Legacy rows must migrate independently");
        Check(migrated.Entries[0] with { Id = Guid.Empty } == direct &&
            migrated.Entries[1] with { Id = Guid.Empty } == viaDirectory,
            "Migration must preserve pin, username, relay identity, STUN and recency");

        Check(DirectEndpointList.TryParse("pc.lan:48200\r\n[fd00::8]:48200", null, out var addresses) &&
            addresses.SequenceEqual([new("pc.lan", 48200), new("fd00::8", 48200)]),
            "Saved candidates must support names and IPv6");
        Check(!DirectEndpointList.TryParse("pc.example:48200", new("pc.example", 48200), out _) &&
            !DirectEndpointList.TryParse("PC.LAN:48200\npc.lan:48200", null, out _) &&
            !DirectEndpointList.TryParse("pc.lan:0", null, out _), "Bad ports and duplicate candidates must be rejected");
        string tooMany = string.Join('\n', Enumerable.Range(1, DirectEndpointList.MaximumAdditional + 1)
            .Select(index => $"pc{index}.lan:48200"));
        Check(!DirectEndpointList.TryParse(tooMany, null, out _), "Too many saved candidates must be rejected");
        migrated.Entries[1] = migrated.Entries[1] with { AdditionalEndpoints = addresses, PathPreference = ConnectionPathPreference.RelayOnly };
        string json = migrated.Write();
        var roundTrip = SavedHostDocument.Read(json);
        Check(roundTrip.Entries[1].AddressPreference == AddressFamilyPreference.PreferIPv6, "Default address family");
        foreach (var family in Enum.GetValues<AddressFamilyPreference>())
        {
            var copy = roundTrip with { Entries = [roundTrip.Entries[1] with { AddressPreference = family }] };
            string saved = copy.Write();
            Check(saved.Contains($"\"addressFamilyPreference\":\"{family.WireName()}\"") &&
                SavedHostDocument.Read(saved).Entries.Single().AddressPreference == family, "Address preference persistence");
        }
        Check(roundTrip.Format == SavedHostDocument.CurrentFormat && roundTrip.Write() == json &&
            roundTrip.Entries[1].AdditionalEndpoints!.SequenceEqual(addresses) &&
            roundTrip.Entries[1].PathPreference == ConnectionPathPreference.RelayOnly &&
            roundTrip.Entries[0].PathPreference == ConnectionPathPreference.Automatic,
            "Saved identifiers and candidates must survive repeated reads");
        var specified = migrated.Entries[1] with
        {
            PathPreference = ConnectionPathPreference.SpecifiedDirect,
            RequiredDirectEndpoint = addresses[1]
        };
        var alias = relay with { DeviceId = "234567890" };
        specified = specified with { AdditionalDirectoryAliases = [alias] };
        migrated.Entries[1] = specified;
        var restored = SavedHostDocument.Read(migrated.Write()).Entries[1];
        Check(restored.PathPreference == specified.PathPreference && restored.RequiredDirectEndpoint == addresses[1],
            "Specified endpoint must persist independently of the primary route");
        Check(restored.AdditionalDirectoryAliases!.SequenceEqual([alias]), "Aliases must preserve the pinned device identity");
        migrated.Entries[1] = specified with { AdditionalDirectoryAliases = [relay] };
        Reject(() => migrated.Write());
        migrated.Entries[1] = specified with { AdditionalDirectoryAliases = [alias with { HostFingerprint = new string('B', 64) }] };
        Reject(() => migrated.Write());
        migrated.Entries[1] = specified with { RequiredDirectEndpoint = null };
        Reject(() => migrated.Write());
        Reject(() => SavedHostDocument.Read(json.Replace("\"Format\":3", "\"Format\":99", StringComparison.Ordinal)));
        roundTrip.Entries.Add(roundTrip.Entries[0]);
        Reject(() => roundTrip.Write());
        Console.WriteLine("PASS Android saved host migration, pinned identity, bounded addresses and version checks");
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid saved host document accepted");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
