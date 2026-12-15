#if WINDOWS
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

static class DeviceProfileMigrationChecks
{
    public static void Run()
    {
        string folder = Directory.CreateTempSubdirectory("relaxdesk-profile-").FullName;
        try
        {
            string path = Path.Combine(folder, "devices.json");
            var store = new SavedComputerStore(path);
            var directory = new DeviceDirectorySettings(new Uri("https://fixture.example/"), Guid.NewGuid());
            var relay = new DeviceRelayTarget(directory, "123456789", new string('B', 64));
            var endpoint = new ConnectionEndpoint("pc.example", 48200);
            var direct = new SavedComputer(Guid.NewGuid(), "Desk", endpoint, null, "fixture-user",
                new(), Guid.NewGuid(), true, DateTimeOffset.UtcNow);
            var legacy = new SavedComputers(1, [direct, direct with
            {
                Id = Guid.NewGuid(), Endpoint = null, Relay = relay, CredentialId = Guid.NewGuid()
            }], true, true, [directory]);
            byte[] original = JsonSerializer.SerializeToUtf8Bytes(legacy);
            File.WriteAllBytes(path, original);
            var migrated = store.Load()!;
            Check(migrated.Format == SavedComputerStore.CurrentFormat && migrated.SaveThumbnails && migrated.ListView &&
                migrated.DirectoryServers!.SequenceEqual([directory]) &&
                migrated.Entries.Select(e => (e.Id, e.CredentialId, e.TrustKey, e.Favorite))
                    .SequenceEqual(legacy.Entries.Select(e => (e.Id, e.CredentialId, e.TrustKey, e.Favorite))),
                "migration preserves each entry and its original trust key");
            Check(File.ReadAllBytes(path + ".bak").SequenceEqual(original), "original document kept as backup");
            byte[] upgraded = File.ReadAllBytes(path);
            store.Load();
            Check(File.ReadAllBytes(path).SequenceEqual(upgraded), "repeated migration does not rewrite the file");

            var extra = new ConnectionEndpoint("lan.example", 48200);
            var alias = relay with { DeviceId = "234567891" };
            var profile = direct with { AdditionalEndpoints = [extra], AdditionalDirectoryAliases = [alias],
                VerifiedHostFingerprint = relay.HostFingerprint, PathPreference = ConnectionPathPreference.SpecifiedDirect,
                RequiredDirectEndpoint = extra };
            store.Update(current => current! with { Entries = [profile, migrated.Entries[1]] });
            var stored = store.Load()!.Entries[0];
            Check(stored.AdditionalDirectoryAliases!.SequenceEqual([alias]) &&
                stored.PathPreference == ConnectionPathPreference.SpecifiedDirect && stored.RequiredDirectEndpoint == extra &&
                migrated.Entries.All(entry => entry.PathPreference == ConnectionPathPreference.Automatic),
                "extra endpoints, verified directory aliases and path preference round-trip");
            try
            {
                store.Update(current => current! with { Entries = [profile with
                {
                    AdditionalDirectoryAliases = [alias with { HostFingerprint = new string('D', 64) }]
                }] });
                throw new InvalidOperationException("Mismatched fingerprint accepted");
            }
            catch (InvalidDataException) { }

            store.Update(current => current! with { Entries = [profile] }, replaceBackup: true);
            File.WriteAllText(path, "{");
            Check(store.Load()!.Entries.Single().Id == direct.Id, "recovery copy does not resurrect a deleted device");

            File.WriteAllText(path, "{");
            File.WriteAllBytes(path + ".bak", original);
            Check(store.Load()!.Format == SavedComputerStore.CurrentFormat &&
                File.ReadAllBytes(path + ".bak").SequenceEqual(original), "corrupt primary recovers and migrates from v1 backup");
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("PASS Windows device profile migration, trust keys, alias identity and recovery");
    }

    static void Check(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException(check);
    }
}
#endif
