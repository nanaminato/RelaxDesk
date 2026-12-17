using RelaxDesk.Viewer.Devices;
using System.IO;
using System.Text;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Verification;

internal static class ConnectionFileVerification
{
    internal static void Run()
    {
        string hostPin = new('A', 64), directoryPin = new('B', 64);
        var directory = new DeviceDirectorySettings(new Uri("https://directory.example/"), Guid.NewGuid(), directoryPin);
        var relay = new DeviceRelayTarget(directory, "123456789", hostPin);
        var direct = new ConnectionEndpoint("desk.example", 48200);
        var backup = new ConnectionEndpoint("backup.example", 48200);
        var profile = new SavedComputer(Guid.NewGuid(), "测试", direct, null, "local-user",
            ViewerPreferences.OfficeDefaults with
            {
                FramesPerSecond = 60,
                MicrophoneDeviceId = "local-microphone-id",
                LoginNames = [new("other.example:48200", "private-login-name")]
            }, Guid.NewGuid(), true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        {
            VerifiedHostFingerprint = hostPin,
            PreferredDisplay = new string('C', 64),
            AdditionalDirectoryAliases = [relay],
            AdditionalEndpoints = [backup],
            PathPreference = ConnectionPathPreference.SpecifiedDirect,
            RequiredDirectEndpoint = backup
        };
        int checks = 0;
        void Check(bool result)
        {
            if (!result) throw new InvalidOperationException($"Connection file contract {checks + 1} failed");
            checks++;
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidDataException or JsonException) { checks++; return; }
            throw new InvalidOperationException($"Connection file contract {checks + 1} accepted invalid data");
        }
        byte[] data = ComputerConnectionFile.From(profile, null).Encode();
        string json = Encoding.UTF8.GetString(data);
        foreach (var excluded in new[] { "credentialId", "lastConnectedAt", "verifiedHostFingerprint",
            profile.Id.ToString(), profile.CredentialId.ToString()!, "local-microphone-id", "private-login-name", directoryPin,
            profile.PreferredDisplay! })
            Check(!json.Contains(excluded, StringComparison.Ordinal));
        var file = ComputerConnectionFile.Decode(data);
        Check(file.Name == profile.Name && file.Endpoint == direct && file.HostFingerprint == hostPin &&
            file.Preferences.FramesPerSecond == 60 && file.UserName == profile.UserName);
        string preview = ComputerManagerWindow.DescribeConnectionFileRoutes(file);
        Check(preview.Contains(direct.ToString(), StringComparison.Ordinal) &&
            preview.Contains($"{Core.Localization.Strings.Get("Devices.RequiredEndpoint")} · {backup}", StringComparison.Ordinal) &&
            preview.Contains($"{Core.Localization.Strings.Get("Devices.AdditionalAddresses")}{Environment.NewLine}{backup}", StringComparison.Ordinal) &&
            preview.Contains(directory.Origin.AbsoluteUri, StringComparison.Ordinal) &&
            preview.Contains(relay.DeviceId, StringComparison.Ordinal) &&
            preview.Contains(Core.Localization.Strings.Get("Devices.SpecifiedDirect"), StringComparison.Ordinal));
        Check(!preview.Contains(hostPin, StringComparison.Ordinal) && !preview.Contains(directoryPin, StringComparison.Ordinal));
        Reject(() => file.CreateComputer("", []));
        Reject(() => file.CreateComputer(directoryPin, []));
        var restored = file.CreateComputer(hostPin, [directory]);
        Check(restored.Id != profile.Id && restored.CredentialId is null && restored.LastConnectedAt is null && !restored.Favorite);
        Check(restored.RequiredDirectEndpoint == backup && restored.AdditionalEndpoints!.SequenceEqual(profile.AdditionalEndpoints!) &&
            restored.AdditionalDirectoryAliases!.Single() == relay);
        Check(file.CreateComputer(hostPin, []).AdditionalDirectoryAliases!.Single().Directory.CertificateSha256 is null);
        var unrelatedDirectories = new[]
        {
            directory with { ServerId = Guid.NewGuid() },
            directory with { Origin = new Uri("https://other-directory.example/") }
        };
        var unmatchedDirectory = file.CreateComputer(hostPin, unrelatedDirectories).AdditionalDirectoryAliases!.Single().Directory;
        Check(unmatchedDirectory.Origin == directory.Origin && unmatchedDirectory.ServerId == directory.ServerId &&
            unmatchedDirectory.CertificateSha256 is null);
        Check(file.CreateComputer(hostPin, [.. unrelatedDirectories, directory])
            .AdditionalDirectoryAliases!.Single().Directory == directory);

        var relayOnly = profile with { Endpoint = null, Relay = relay, AdditionalDirectoryAliases = null,
            PathPreference = ConnectionPathPreference.RelayOnly, RequiredDirectEndpoint = null };
        var relayFile = ComputerConnectionFile.Decode(ComputerConnectionFile.From(relayOnly, null).Encode());
        Check(relayFile.CreateComputer(hostPin, [directory]).Relay == relay);
        Check(ComputerManagerWindow.DescribeConnectionFileRoutes(relayFile).Contains(
            Core.Localization.Strings.Get("Devices.RelayOnly"), StringComparison.Ordinal));
        var dual = profile with
        {
            Relay = relay, AdditionalDirectoryAliases = null,
            PathPreference = ConnectionPathPreference.Automatic, RequiredDirectEndpoint = null
        };
        var dualFile = ComputerConnectionFile.Decode(ComputerConnectionFile.From(dual, null).Encode());
        var dualRestored = dualFile.CreateComputer(hostPin, [directory]);
        string dualPreview = ComputerManagerWindow.DescribeConnectionFileRoutes(dualFile);
        Check(dualFile.Endpoint == direct && dualFile.Directory?.DeviceId == relay.DeviceId &&
            dualRestored.Endpoint == direct && dualRestored.Relay == relay &&
            dualRestored.Address.Contains(direct.ToString(), StringComparison.Ordinal) &&
            dualRestored.Address.Contains(relay.DeviceId, StringComparison.Ordinal) &&
            dualPreview.Contains(direct.ToString(), StringComparison.Ordinal) &&
            dualPreview.Contains(relay.DeviceId, StringComparison.Ordinal));
        var noPin = profile with { VerifiedHostFingerprint = null, AdditionalDirectoryAliases = null };
        var unpinned = ComputerConnectionFile.Decode(ComputerConnectionFile.From(noPin, null).Encode());
        Check(unpinned.HostFingerprint is null && unpinned.CreateComputer(hostPin, []).VerifiedHostFingerprint == hostPin);
        Reject(() => ComputerConnectionFile.Decode(new byte[ComputerConnectionFile.MaximumBytes + 1]));
        Reject(() => ComputerConnectionFile.Decode(Encoding.UTF8.GetBytes(json.Replace("\"version\": 1", "\"version\": 2"))));
        Reject(() => ComputerConnectionFile.Decode(Encoding.UTF8.GetBytes(json.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"))));
        Reject(() => ComputerConnectionFile.Decode(Encoding.UTF8.GetBytes(json.Replace("\"version\": 1", "\"version\": 1, \"password\": \"fixture\""))));
        Reject(() => ComputerConnectionFile.Decode(Encoding.UTF8.GetBytes(json.Replace(
            "\"origin\":", $"\"certificateSha256\": \"{directoryPin}\", \"origin\":"))));
        Reject(() => (file with { Name = "test\nvalue" }).Encode());
        Reject(() => (file with { AdditionalEndpoints = [direct] }).Encode());
        Reject(() => (file with { Preferences = file.Preferences with { MicrophoneDeviceId = "non-portable" } }).Encode());
        Console.WriteLine($"PASS {checks} connection file serialization, bounds, credential isolation and fingerprint contracts");
    }
}
