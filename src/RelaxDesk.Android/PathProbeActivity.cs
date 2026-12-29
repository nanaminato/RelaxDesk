#if RELAY_HEADER_TEST && DEBUG
using Android.App;
using Android.OS;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Tests.Rendezvous;

namespace RelaxDesk.Mobile;

// Only run-as can put the single-use test request in this isolated debug APK.
[Activity(Name = "com.relaxdesk.test.relayheaders.PathProbe", Exported = true)]
public sealed class PathProbeActivity : Activity
{
    protected override async void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        string root = FilesDir!.AbsolutePath;
        string path = Path.Combine(root, "path-request");
        if (!File.Exists(path)) { Finish(); return; }
        var steps = new ConcurrentQueue<string>();
        string result;
        try
        {
            string[] request = File.ReadAllLines(path);
            File.Delete(path);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            using var session = new RemoteDesktopSession { PictureMode = AndroidPictureMode.RgbLossless };
            var final = await Task.Run(() => session.ProbePath(request, steps, timeout.Token));
            result = $"PASS video={final.Video} control={final.Control}";
        }
        catch (Exception error)
        {
            result = $"FAIL {error.GetType().Name} stage={error.TargetSite?.DeclaringType?.Name}";
        }
        File.WriteAllLines(Path.Combine(root, "path-report"), steps.Append(result));
        Finish();
    }
}

internal sealed partial class RemoteDesktopSession
{
    internal async Task<SessionPaths> ProbePath(string[] request, ConcurrentQueue<string> steps, CancellationToken token)
    {
        var target = JsonSerializer.Deserialize<DeviceRelayTarget>(request[0])!;
        if (!target.Directory.Origin.IsLoopback) throw new InvalidDataException();
        using var relay = new DeviceRelayTransport(target);
        bool ice = request[1] == "ice";
        int port = int.Parse(request[2]);
        ECDsa Open()
        {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(request[3]), out _);
            return key;
        }
        // Match a reconnect after the first session has initialized Android TLS.
        if (!ice && !(await HostStatusProtocol.Probe(new("10.0.2.2", port), target.HostFingerprint, token)).Reachable)
            throw new IOException("Emulator gateway did not reach the fixture");
        using var client = CreateSessionClient(relay, target, AddressFamilyPreference.PreferIPv6,
            ConnectionPathPreference.Automatic, null, ice ? [] : [new("10.0.2.2", port)],
            new ApprovedDirectPathCache(), Guid.NewGuid(), true, true, true, NetworkMode.Auto,
            null, Guid.NewGuid().ToString("N"), videoPreferences, Open, null, () => 0);
        client.ConnectionStepChanged += step =>
        {
            if (step.StartsWith("route ", StringComparison.Ordinal)) steps.Enqueue(step);
        };
        client.IceRecoveryDiagnostic += message =>
        {
            if (message == "quic_control_recovery result=committed" ||
                message.StartsWith("ice_nomination ", StringComparison.Ordinal) ||
                message.StartsWith("ice_fallback ", StringComparison.Ordinal)) steps.Enqueue(message);
        };
        await client.ConnectWithPassword(target.DeviceId, port, target.HostFingerprint, "relay-fixture", request[4],
            (_, _) => throw new IOException("Unexpected trust request"), token, reconnectOnly: true);
        var frame = await client.Video.Read(token);
        client.ConfirmVideoPath(frame);
        var tcp = ice ? SessionPath.Relay : SessionPath.DirectTcp;
        if (!client.SupportsQuicRecovery || client.ReadConfirmedPaths() is not { } first ||
            first.Control != tcp || first.Video != tcp || client.ControlUsesQuic)
            throw new IOException("Wrong initial route");
        await client.WriteControl(new("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), token);
        return await RelayPathProbe.Exercise(client, frame, "android", tcp, ice, !ice, true, steps, token);
    }
}
#endif
