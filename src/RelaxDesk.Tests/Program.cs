using System.Buffers.Binary;
using System.Globalization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Tests;
using RelaxDesk.Tests.Audio;
using RelaxDesk.Tests.Clipboard;
using RelaxDesk.Tests.Connection;
using RelaxDesk.Tests.Display;
using RelaxDesk.Tests.Input;
using RelaxDesk.Tests.Media;
using RelaxDesk.Tests.Rendezvous;
using RelaxDesk.Tests.Session;
using RelaxDesk.Tests.Transfers;
using RelaxDesk.Tests.Transport;

switch (args)
{
#if WINDOWS
    case ["--qsv-refresh"]:
        QsvRefreshChecks.Run(); return;
    case ["--relay-path-android", var androidHost, "control" or "ice", var selector] when int.TryParse(selector, out int transport) && transport > 0:
        DeviceRelayChecks.AndroidPathTransport = transport;
        await DeviceDirectoryChecks.Run(androidHost, new(() => null, (_, _) => throw new InvalidOperationException(),
            true, PathScenario: args[2]));
        return;
    case ["--relay-path-matrix", var pathHost, "sample" or "baseline" or "control" or "datagrams" or "timeout" or "ice" or "refused" or "blocked" or "no-quic" or "explicit" or "wrong-pin" or "no-ice"]:
        await DeviceDirectoryChecks.Run(pathHost, new(() => LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
            RelaxDesk.Windows.Transport.WindowsQuicDatagrams.Connect, true, PathScenario: args[2]));
        return;
    case ["--relay-header-fixture" or "--relay-ipv6-fixture", var native]:
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
            typeof(RelaxDesk.Windows.Transport.WindowsQuicDatagrams).Assembly,
            (name, _, _) => name == "RelaxDesk.Native.dll" ? System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(native)) : 0);
        await RelayHeaderFixture.Run(cert =>
        {
            var server = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.ListenRelay(cert);
            return (server, server.Port);
        }, args[0] == "--relay-ipv6-fixture" ? cert =>
        {
            var server = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.Listen(System.Net.IPAddress.Loopback, cert);
            return (server, server.Port);
        } : null);
        return;
    case ["--relay-nat-host" or "--relay-nat-viewer" or "--relay-nat-both" or "--relay-nat-blocked" or "--relay-nat-idle", var natHost]:
        DeviceRelayChecks.NatMode = args[0]["--relay-nat-".Length..];
        DeviceRelayChecks.RelayQuicConnect = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.ConnectRelay;
        await DeviceDirectoryChecks.Run(natHost); return;
    case ["--relay-lab-wss" or "--relay-lab-quic", var labHost, "host" or "viewer"]:
        DeviceRelayChecks.SampleMode = args[0]["--relay-lab-".Length..];
        DeviceRelayChecks.LabSide = args[2];
        DeviceRelayChecks.RelayQuicConnect = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.ConnectRelay;
        await DeviceDirectoryChecks.Run(labHost); return;
    case ["--relay-sample-wss" or "--relay-sample-quic", var sampleHost]:
        DeviceRelayChecks.SampleMode = args[0]["--relay-sample-".Length..];
        DeviceRelayChecks.RelayQuicConnect = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.ConnectRelay;
        await DeviceDirectoryChecks.Run(sampleHost); return;
    case ["--relay-host-quic" or "--relay-host-quic-auto" or "--relay-host-quic-loss" or "--relay-host-quic-timeout", var relayQuicHost]:
        DeviceRelayChecks.AttachmentLoss = args[0] switch
        {
            "--relay-host-quic-loss" => [(1, 0), (0, 1)],
            "--relay-host-quic-timeout" => [(0, 3), (1, 1)],
            _ => null
        };
        DeviceRelayChecks.EmptyIceBeforeRelay = args[0] == "--relay-host-quic-auto";
        DeviceRelayChecks.RelayQuicConnect = RelaxDesk.Windows.Transport.WindowsQuicDatagrams.ConnectRelay;
        await DeviceDirectoryChecks.Run(relayQuicHost); return;
    case ["--video-chart-check"]:
    {
        var chart = new byte[1640 * 640 * 4];
        for (int phase = 0; phase < 16; phase++)
        {
            RelaxDesk.Windows.Verification.VideoLabChart.Paint(chart, phase);
            if (RelaxDesk.Windows.Verification.VideoLabChart.Measure(chart) != (0d, 0d))
                throw new InvalidDataException("Synthetic chart reference mismatch");
        }
        Array.Clear(chart);
        try
        {
            RelaxDesk.Windows.Verification.VideoLabChart.Measure(chart);
            throw new InvalidDataException("Missing marker accepted");
        }
        catch (IOException e) when (e.Message == "Unreadable chart marker") { }
        Console.WriteLine("PASS 16 reference phases and missing chart marker");
        return;
    }
    case ["--netlab-path", var fixtureHost, "Direct" or "DirectQuic" or "P2P" or "Relay"] when NetLabHop.Enabled:
        DeviceRelayChecks.NetLabPath = args[2];
        await DeviceDirectoryChecks.Run(fixtureHost);
        return;
    case ["--netlab-android"] when NetLabHop.Enabled:
        using (var proxy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 49328))
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(32)))
        {
            proxy.Start();
            Console.WriteLine("Android gateway ready");
            try { await NetLabHop.Proxy(proxy, new(System.Net.IPAddress.Loopback, 49327), stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        return;
#endif
    case ["--weak-network-recovery"]:
        Console.WriteLine($"PASS {await VideoStallChecks.Run()} weak network recovery checks"); return;
    case ["--datagram-repair"]:
        Console.WriteLine($"PASS {await DatagramVideoChecks.Run(includeSockets: false)} video datagram checks"); return;
    case ["--short-optimizations"]:
        await ShortOptimizationChecks.Run(report: true); return;
    case ["--pipeline-metrics"]:
        Console.WriteLine($"PASS {await MetricsChecks.Run()} pipeline metrics checks"); return;
    case ["--display-switch"]:
        Console.WriteLine($"PASS {await DisplaySwitchChecks.Run()} display switch checks"); return;
    case ["--display-window-layout"]:
        DisplayWindowLayoutChecks.Run(); return;
    case ["--display-video-channel"]:
        await DisplayVideoChannelChecks.Run(); return;
    case ["--automatic-quality-network-model"]:
        AutomaticQualityNetworkChecks.Run(report: true); return;
    case ["--video-protection-replay"]:
        await VideoImpairmentReplay.Protection(report: true); return;
    case ["--video-impairment-replay", .. var replayOptions]:
        await VideoImpairmentReplay.Run(replayOptions); return;
    case ["--datagram-slice-loss"]:
        await DatagramVideoChecks.VerifySliceLoss(); return;
    case ["--datagram-loss-model"]:
        await DatagramVideoChecks.MeasureLossModel(); return;
    case ["--microphone-contracts"]:
        await MicrophoneChecks.Run(); return;
    case ["--totp-admission"]:
        TotpAdmissionChecks.Run(); return;
    case ["--clipboard-content"]:
        await ClipboardContentChecks.Run(); return;
    case ["--clipboard-files"]:
        await ClipboardFileChecks.Run(); return;
    case ["--clipboard-recovery-tls"]:
        try { Console.WriteLine($"PASS {await UnifiedSessionChecks.Run(clipboardRecoveryOnly:true)} TLS clipboard recovery and session profile checks"); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
        return;
    case ["--audio-core-contracts"]:
        Console.WriteLine($"PASS {await AudioChecks.Run() + await AudioDatagramChecks.Run() + AudioDriftChecks.Run()} audio protocol and playout checks");
        return;
    case ["--audio-recovery-tls"]:
        Console.WriteLine($"PASS {await UnifiedSessionChecks.Run(audioRecoveryOnly: true)} TLS audio recovery and session profile checks");
        return;
    case ["--worker-restart"]:
        Console.WriteLine($"PASS {WorkerRestartChecks.Run()} worker restart checks"); return;
    case ["--host-listen"]:
        await HostListenChecks.Run(); return;
    case ["--relay-header-fixture"]:
        await RelayHeaderFixture.Run(); return;
    case ["--relay-udp"]:
        await RelayUdpChecks.Run(); return;
    case ["--relay-udp-load"]:
        await RelayUdpChecks.Wire(load: true); return;
    case ["--relay-association"]:
        await RelayAssociationChecks.Run(); return;
    case ["--ice-native-family"]:
        await IceCandidateChecks.Native(); return;
    case ["--ice-candidates"]:
        IceCandidateChecks.Run(); await IceCandidateChecks.CheckExchange(); return;
    case ["--session-attachment"]:
        await SessionAttachmentChecks.Run(); return;
    case ["--slow-rgb-fallback"]:
        await QuicMediaAttachmentChecks.VerifySlowRgbFallback(); return;
    case ["--unified-session"]:
        Console.WriteLine($"PASS {await UnifiedSessionChecks.Run()} TLS session profile checks"); return;
    case ["--loopback-relay"]:
        await LoopbackRelayChecks.Run(); return;
    case ["--signin-relay", var smokePath]:
        await DeviceDirectoryChecks.Run(signInTest: smokePath); return;
    case ["--device-directory"]:
        await DeviceDirectoryChecks.Run(); return;
    case ["--relay-soak", var soakSeconds]:
        await DeviceDirectoryChecks.Run(soakDuration: RelaySoakDuration(soakSeconds));
        return;
    case ["--video-settings"]:
        Console.WriteLine($"PASS {await VideoSettingsChecks.Run() + AutomaticVideoQualityChecks.Run()} video settings and automatic quality checks"); return;
    case ["--quic-media"]:
        Console.WriteLine($"PASS {await QuicMediaAttachmentChecks.Run()} QUIC media contracts"); return;
    case ["--quic-streams"]:
        await QuicStreamChecks.Run(); return;
    case ["--control-fallback"]:
        await ControlFallbackChecks.Run(); return;
    case ["--relay-host", var relayHostPath]:
        await DeviceDirectoryChecks.Run(relayHostPath); return;
    case ["--relay-standby-unavailable", var unavailableStandbyHostPath]:
        await DeviceDirectoryChecks.Run(unavailableStandbyHostPath, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true, StandbyUnavailable: true));
        return;
    case ["--relay-file-reattach", var fileRecoveryHostPath]:
        await DeviceDirectoryChecks.Run(fileRecoveryHostPath, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true, SameSessionFileRecovery: true));
        return;
}

if (args.Length is 2 or 3 && args[0] == "--relay-direct-control-migration")
{
    await DeviceDirectoryChecks.Run(args[1], new(() => null,
        (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
        MoveControlToDirectTcp: true, WpfDirectControlViewer: args.Length == 3 ? args[2] : null));
    return;
}
switch (args)
{
    case ["--relay-direct-control-bind-loss", var bindLossHost]:
        await DeviceDirectoryChecks.Run(bindLossHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true, DropDirectControlBinding: true));
        return;
    case ["--relay-direct-control-baseline", var baselineControlHost]:
        await DeviceDirectoryChecks.Run(baselineControlHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true, MeasureRelayControlBaseline: true));
        return;
    case ["--relay-direct-control-legacy-host", var legacyControlHost]:
        await DeviceDirectoryChecks.Run(legacyControlHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            ExpectLegacyControl: true));
        return;
    case ["--relay-direct-control-disabled", var disabledControlHost]:
        await DeviceDirectoryChecks.Run(disabledControlHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            ExpectLegacyControl: true, DisableDirectControlMigration: true));
        return;
    case ["--relay-direct-control-delayed-relay", var delayedControlHost]:
        await DeviceDirectoryChecks.Run(delayedControlHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            MoveControlToDirectTcp: true, DelayRelayControlFallback: true));
        return;
    case ["--relay-direct-control-standby-loss", var standbyLossHost]:
        await DeviceDirectoryChecks.Run(standbyLossHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            MoveControlToDirectTcp: true, CutControlStandbyFirst: true));
        return;
    case ["--relay-direct-control-wpf-reconnect", var wpfRecoveryHost, var wpfRecoveryViewer]:
        await DeviceDirectoryChecks.Run(wpfRecoveryHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            WpfDirectControlViewer: wpfRecoveryViewer, WpfReconnectAfterControlLoss: true));
        return;
    case ["--relay-wpf-denied-first-frame", var deniedHost, var deniedViewer]:
        await DeviceDirectoryChecks.Run(deniedHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false,
            WpfDirectControlViewer: deniedViewer, WpfRejectApproval: true));
        return;
    case ["--relay-wpf-control-baseline", var baselineHost, var baselineViewer]:
        await DeviceDirectoryChecks.Run(baselineHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false,
            WpfDirectControlViewer: baselineViewer, DisableDirectControlMigration: true));
        return;
    case ["--relay-direct-control-wpf-file-reattach", var wpfFileRecoveryHost, var wpfFileRecoveryViewer]:
        await DeviceDirectoryChecks.Run(wpfFileRecoveryHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            WpfDirectControlViewer: wpfFileRecoveryViewer, WpfFileReattachWithDirectControl: true));
        return;
    case ["--relay-direct-control-traffic", var trafficHost, "baseline" or "migration"]:
    {
        bool migrate = args[2] == "migration";
        await DeviceDirectoryChecks.Run(trafficHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            MoveControlToDirectTcp: migrate, MeasureRelayControlBaseline: !migrate, MeasureControlTraffic: true));
        return;
    }
    case ["--relay-direct-control-idle", var idleDirectControlHost]:
        await DeviceDirectoryChecks.Run(idleDirectControlHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            MoveControlToDirectTcp: true, ControlIdleSoak: true));
        return;
    case ["--relay-direct-control-sequential", var sequentialHost, .. var sequentialOptions]:
    {
        bool migrate = sequentialOptions.Length == 0 || sequentialOptions[0] == "migration";
        int sessions = 10;
        if (sequentialOptions.Length > 3 || sequentialOptions.Length > 0 && sequentialOptions[0] is not ("baseline" or "migration") ||
            sequentialOptions.Length >= 2 && (!int.TryParse(sequentialOptions[1], NumberStyles.None, CultureInfo.InvariantCulture, out sessions) ||
                                              sessions is < 1 or > 30) || sequentialOptions.Length == 3 && sequentialOptions[2] is not ("deflate" or "software"))
            throw new ArgumentException("Expected optional mode baseline|migration, session count 1–30 and codec deflate|software");
        await DeviceDirectoryChecks.Run(sequentialHost, new(() => null,
            (_, _) => throw new IOException("Unexpected UDP connection"), false, StartWithDirectTcp: true,
            MoveControlToDirectTcp: migrate, SequentialDirectControlSessions: sessions,
            SequentialCodec: sequentialOptions.Length == 3 ? sequentialOptions[2] : null));
        return;
    }
    case ["--relay-container", var relayOrigin, var relayCertificate, var containerHostPath]:
        await DeviceRelayChecks.RunContainer(relayOrigin, relayCertificate, containerHostPath); return;
    case ["--relay-container-capacity", var capacityOrigin, var capacityCert, var capacityCount, var duration]:
        if (!int.TryParse(capacityCount, out int capacitySessions) || capacitySessions is < 1 or > 128 ||
            !int.TryParse(duration, out int seconds) || seconds is < 15 or > 7200 || seconds % 15 != 0)
            throw new ArgumentException("Expected 1–128 sessions and 15–7200 seconds in 15-second windows");
        await DeviceRelayChecks.RunContainer(capacityOrigin, capacityCert, null, TimeSpan.FromSeconds(seconds), capacitySessions);
        return;
    case ["--relay-container-soak", var soakOrigin, var soakCertificate, var containerSeconds]:
        await DeviceRelayChecks.RunContainer(soakOrigin, soakCertificate, hostPath: null, soakDuration: RelaySoakDuration(containerSeconds));
        return;
}

#if WINDOWS
if (args is ["--relay-background-ice-idle", var backgroundIdleHostPath, "initial" or "reconnect"])
{
    await WindowsIceRelayChecks.RunIdleBackgroundRecovery(backgroundIdleHostPath, tcpReconnect: args[2] == "reconnect");
    return;
}
if (args is ["--relay-control-fallback", var controlFallbackHostPath])
{
    await WindowsIceRelayChecks.RunControlFallback(controlFallbackHostPath);
    return;
}
if (args is ["--relay-control-fallback-idle", var idleControlFallbackHostPath])
{
    await WindowsIceRelayChecks.RunControlFallback(idleControlFallbackHostPath, idleSoak: true);
    return;
}
if (args is ["--relay-direct-tcp-then-ice-idle", var idleDirectTcpHostPath])
{
    await WindowsIceRelayChecks.RunDirectTcpThenIce(idleDirectTcpHostPath, soak: true);
    return;
}
if (args is ["--relay-direct-tcp-then-ice", var directTcpHostPath])
{
    await WindowsIceRelayChecks.RunDirectTcpThenIce(directTcpHostPath);
    return;
}
if (args is ["--relay-background-ice-network-change", var networkChangeHostPath])
{
    await WindowsIceRelayChecks.RunBackgroundNetworkChange(networkChangeHostPath);
    return;
}
if (args is ["--relay-background-ice", var recoveryHostPath])
{
    await WindowsIceRelayChecks.RunBackgroundRecovery(recoveryHostPath);
    return;
}
if (args is ["--relay-background-ice-disabled", var rollbackIceHostPath])
{
    await WindowsIceRelayChecks.RunBackgroundRollback(rollbackIceHostPath);
    return;
}
if (args is ["--relay-background-ice-delay", var delayedRecoveryHostPath])
{
    await WindowsIceRelayChecks.RunDelayedBackgroundRecovery(delayedRecoveryHostPath);
    return;
}
if (args is ["--relay-background-ice-delay-loss", var lossyRecoveryHostPath])
{
    await WindowsIceRelayChecks.RunDelayedBackgroundRecovery(lossyRecoveryHostPath, injectLoss: true);
    return;
}
if (args is ["--relay-background-ice-quic-failure", var failedQuicRecoveryHostPath])
{
    await DeviceDirectoryChecks.Run(failedQuicRecoveryHostPath,
        new(() => LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6) ?? throw new IOException("ICE agent missing"),
            (_, _) => throw new IOException("Simulated QUIC attachment failure"), false,
            BackgroundRecovery: true, FailQuicAfterNomination: true));
    return;
}
if (args is ["--device-profile-migration"]) { DeviceProfileMigrationChecks.Run(); return; }
if (args is ["--native-quic-streams"]) { await WindowsNativeQuicStreams.Run(); return; }
if (args is ["--guest-direct"]) { await GuestDirectChecks.Run(); return; }
if (args is ["--relay-host-ice", var iceHostPath])
{
    await WindowsIceRelayChecks.Run(iceHostPath);
    return;
}
#endif
static TimeSpan RelaySoakDuration(string value)
{
    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 1 or > 1800)
        throw new ArgumentException("Relay soak requires a duration of 1–1800 seconds");
    return TimeSpan.FromSeconds(seconds);
}
await HostListenChecks.Run();
IceCandidateChecks.Run();
await IceCandidateChecks.CheckExchange();
await DeviceDirectoryChecks.Run();
await QuicStreamChecks.Run();
await ControlFallbackChecks.Run();
await SessionAttachmentChecks.Run();
await LoopbackRelayChecks.Run();
int count = await SessionAdmissionChecks.Run();
count += await ShortOptimizationChecks.Run();
count += NetworkDiagnosticChecks.Run();
TotpAdmissionChecks.Run();
Console.WriteLine($"PASS {count} session admission checks");
void Check(bool result) { if (!result) throw new Exception($"Test {count + 1} failed"); count++; }
async Task Reject(byte[] bytes) { try { await Wire.Read(new MemoryStream(bytes)); throw new Exception("Accepted malformed packet"); } catch (Exception e) when (e is InvalidDataException or EndOfStreamException or System.Text.Json.JsonException) { count++; } }
var gate = new AccessGate(); var input = new Packet("input", 1, Code: 65);
Check(!gate.Accept(input)); gate.Approve(); Check(gate.Accept(input)); Check(!gate.Accept(input)); Check(!gate.Accept(input with { Sequence = 2, X = -1 })); Check(!gate.Accept(input with { Sequence = 2, Kind = "fixture-frame" })); Check(gate.Accept(input with { Sequence = 2 })); gate.Revoke(); Check(!gate.Accept(input with { Sequence = 3 })); gate.Approve(); Check(gate.Accept(input));
using var stream = new MemoryStream(); var packet = new Packet("fixture-frame", 7, 2, 2, [1, 2, 3]); await Wire.Write(stream, packet); stream.Position = 0; var read = await Wire.Read(stream); Check(read.Kind == packet.Kind && read.Sequence == 7 && read.Data!.SequenceEqual(packet.Data!));
foreach (var small in new Packet[]
{
    new("ping-v2", 1), new("ping-v2", 2, QueryVideoQueue: true),
    new("pong-v2", 3, VideoQueue: new(0, 0, 0), QuicSend: new(100, 0), AudioSendQueue: new(0, 0)),
    new("input-v2", 4, Input: new("move", X: 0, Y: 120)),
    new("input-v2", 5, Input: new("key", VirtualKey: 16, RepeatCount: 0))
})
{
    using var compact = new MemoryStream();
    await Wire.Write(compact, small);
    if (small.Kind == "ping-v2") Check(compact.Length < 90);
    compact.Position = 0;
    Check(await Wire.Read(compact) == small);
}
using (var wire = new CountingWireStream())
{
    await Wire.Write(wire, new("input-v2", 1, Input: new("move", X: 20, Y: 30)));
    await Wire.Write(wire, new("ping-v2", 2));
    Check(wire.Writes == 2);
    string largeText = new('x', 8192);
    await Wire.Write(wire, new("fixture", Text: largeText));
    Check(wire.Writes == 3);
    wire.Position = 0;
    Check((await Wire.Read(wire)).Input == new RemoteInput("move", X: 20, Y: 30));
    Check(await Wire.Read(wire) == new Packet("ping-v2", 2));
    Check((await Wire.Read(wire)).Text == largeText && wire.Position == wire.Length);
}
await Reject([]); await Reject([1, 0, 0, 0]); await Reject([255, 255, 255, 255]); byte[] oversized = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(oversized, Wire.Limit + 1); await Reject(oversized); await Reject([5, 0, 0, 0, 123]); await Reject([2, 0, 0, 0, 123, 125, 0]);

var guest = new AccessGate();
guest.Approve([SessionCapabilities.ClipboardText], InputProtocol.Version, allowInput: false);
Check(!guest.TryExecuteInput(input, () => throw new Exception("Guest input executed")));
Check(guest.Allows(SessionCapabilities.ClipboardText));
Check(!guest.AcceptControl(new Packet("ping-v2", 1, DeviceKey: "unexpected")));
Check(guest.AcceptControl(new Packet("ping-v2", 1)));
var revokedInput = new AccessGate();
Check(SessionCapabilities.RequireAll(SessionCapabilities.All).SequenceEqual(SessionCapabilities.All));
revokedInput.Approve();
Check(revokedInput.TryExecuteInput(input, () => { }));
revokedInput.RevokeInput();
Check(!revokedInput.Accept(input with { Sequence = 2 }));
Check(revokedInput.TryExecuteInput(input with { Sequence = 2 }, () => throw new Exception("Revoked input executed")));
Check(!revokedInput.TryExecuteInput(input with { Sequence = 2 }, () => throw new Exception("Replayed input executed")));
Check(revokedInput.AcceptControl(new Packet("ping-v2", 3)));
guest.Revoke();
Check(!guest.Allows(SessionCapabilities.ClipboardText));
Check(!guest.AcceptControl(new Packet("ping-v2", 2)));

using (var commands = new MemoryStream())
{
    Guid grant = Guid.NewGuid();
    string binding = grant.ToString("N");
    var command = new Packet("admin-input", 2, Origin: binding, Input: new("move"));
    await Wire.Write(commands, new("admin-input-heartbeat", 1, Origin: binding));
    await Wire.Write(commands, command);
    await Wire.Write(commands, command);
    commands.Position = 0;
    int applied = 0, released = 0;
    try
    {
        await AdminInputChannel.Run(commands, grant, _ => applied++, () => released++, CancellationToken.None);
        throw new Exception("Administrator input replay allowed");
    }
    catch (InvalidDataException) { Check(applied == 1 && released == 1); }
}
using (var wrongSession = new MemoryStream())
{
    await Wire.Write(wrongSession, new("admin-input", 1, Origin: Guid.NewGuid().ToString("N"), Input: new("move")));
    wrongSession.Position = 0;
    bool released = false;
    try
    {
        await AdminInputChannel.Run(wrongSession, Guid.NewGuid(), _ => throw new Exception("Wrong grant injected"),
            () => released = true, CancellationToken.None);
        throw new Exception("Wrong administrator input grant allowed");
    }
    catch (InvalidDataException) { Check(released); }
}

using (var commands = new MemoryStream())
{
    Guid grant = Guid.NewGuid();
    string binding = grant.ToString("N");
    await Wire.Write(commands, new("admin-input", 1, Origin: binding, Input: new("move")));
    await Wire.Write(commands, new("admin-input-end", 2, Origin: binding));
    long end = commands.Position;
    commands.Position = 0;
    bool applied = false, released = false;
    await AdminInputChannel.Run(commands, grant, _ => applied = true, () =>
    {
        Check(applied && commands.Length == end);
        released = true;
    }, CancellationToken.None);
    commands.Position = end;
    Check(released && await Wire.Read(commands, CancellationToken.None) == new Packet("admin-input-ended", 2, Origin: binding));
}

var modeGate = new AccessGate();
modeGate.Approve();
foreach (string kind in new[] { "admin-input-request-v2", "admin-input-activate-v2", "admin-input-stop-v2", "work-input-ready-v2" })
    Check(!modeGate.AcceptControl(new(kind, 1)));

using (var device = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
using (var publicDevice = DeviceIdentity.Import(DeviceIdentity.Export(device)))
using (var unrelated = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
{
    byte[] challenge = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    byte[] newChallenge = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    string serverPin = new('A', 64);
    var signature = DeviceIdentity.Sign(device, challenge, serverPin);
    Check(DeviceIdentity.Fingerprint(device) == DeviceIdentity.Fingerprint(publicDevice));
    Check(DeviceIdentity.Verify(publicDevice, challenge, serverPin, signature));
    Check(!DeviceIdentity.Verify(publicDevice, newChallenge, serverPin, signature));
    Check(!DeviceIdentity.Verify(publicDevice, challenge, new string('B', 64), signature));
    Check(!DeviceIdentity.Verify(unrelated, challenge, serverPin, signature));
    Check(!modeGate.AcceptControl(new Packet("ping-v2", 3, DeviceKey: DeviceIdentity.Export(device))));
}
count += await InputChecks.Run();
count += await PointerChecks.Run(includeTls: args is not ["--core"]);
count += await MediaChecks.Run();
var adaptive = new QuicBitrateController();
foreach (int ceiling in new[] { 128_000, 256_000, 512_000, 800_000, 1_000_000, 4_000_000 })
    Check(adaptive.Target(ceiling) == ceiling);
Check(adaptive.Target(50_000) == 50_000 && adaptive.Target(0) == 0);
Check(QuicBitrateController.FramesPerSecond(30, 8_000_000) == 30);
Check(QuicBitrateController.FramesPerSecond(30, 256_000) == 16);
Check(QuicBitrateController.FramesPerSecond(30, 128_000) == 8);
Check(QuicBitrateController.FramesPerSecond(30, 100_000) == 6);
Check(QuicBitrateController.FramesPerSecond(30, 64_000) == 5);
Check(QuicBitrateController.FramesPerSecond(5, 64_000) == 5);
adaptive.Observe(new QuicSendStatistics(100, 0));
Check(adaptive.AudioBitrate == 128_000 && adaptive.AudioLossPercent == 0 &&
    adaptive.RecommendedVideoSendLimit(8_000_000, 20_000) == QuicBitrateController.InitialSendLimit);
adaptive.Observe(new QuicSendStatistics(200, 8));
Check(adaptive.Target(8_000_000) == 8_000_000 && adaptive.AudioBitrate == 48_000 && adaptive.AudioLossPercent == 8 &&
    adaptive.RecommendedVideoSendLimit(8_000_000, 20_000) < 248);
adaptive.Observe(new QuicSendStatistics(300, 16));
Check(adaptive.Target(8_000_000) == 6_000_000 && adaptive.Target(4_000_000) == 3_000_000);
Check(adaptive.Target(512_000) == 384_000 && adaptive.Target(256_000) == 192_000 && adaptive.Target(128_000) == 100_000);
for (ulong sent = 400; sent <= 800; sent += 100) adaptive.Observe(new QuicSendStatistics(sent, 16));
Check(adaptive.Target(8_000_000) == 6_000_000 && adaptive.AudioLossPercent == 0);
adaptive.Observe(new QuicSendStatistics(900, 16));
Check(adaptive.Target(8_000_000) == 6_800_000 && adaptive.AudioBitrate == 128_000);
adaptive.Observe(new QuicSendStatistics(905, 20));
Check(adaptive.Target(1_000_000) == 850_000 && adaptive.Target(8_000_000) == 6_800_000);
var subMegabit = new QuicBitrateController();
subMegabit.Observe(new QuicPathStatistics(20_000, 1_000, 0, 0, 0, new(100, 0)));
for (ulong i = 1; i <= 12; i++)
{
    subMegabit.Observe(new QuicPathStatistics(20_000, 1_000, 0, 0, 0, new(100 + i * 50, i * 10)));
    foreach (int ceiling in new[] { 128_000, 256_000, 512_000, 800_000, 1_000_000, 4_000_000 })
        Check(subMegabit.Target(ceiling) <= ceiling && subMegabit.Target(ceiling) >= QuicBitrateController.PolicyFloor);
}
Check(subMegabit.Target(128_000) == 100_000 && subMegabit.Target(256_000) == 100_000 && subMegabit.Target(512_000) == 100_000);
int beforeRttInflation = subMegabit.Target(4_000_000);
for (ulong i = 13; i <= 20; i++)
    subMegabit.Observe(new QuicPathStatistics(120_000, 5_000, 0, 0, 0, new(100 + i * 50, 120)));
Check(subMegabit.Target(4_000_000) == beforeRttInflation);
for (ulong i = 21; i <= 26; i++)
    subMegabit.Observe(new QuicPathStatistics(25_000, 1_000, 0, 0, 0, new(100 + i * 50, 120)));
Check(subMegabit.Target(4_000_000) > beforeRttInflation);
var sparseAdaptive = new QuicBitrateController();
sparseAdaptive.Observe(new QuicSendStatistics(100, 0));
sparseAdaptive.Observe(new QuicSendStatistics(200, 8));
sparseAdaptive.Observe(new QuicSendStatistics(300, 16));
for (int sample = 0; sample < 24; sample++) sparseAdaptive.Observe(new QuicSendStatistics(300, 16));
Check(sparseAdaptive.Target(8_000_000) == 6_000_000);
for (ulong sample = 1; sample < 24; sample++) sparseAdaptive.Observe(new QuicSendStatistics(300 + sample * 4, 16));
Check(sparseAdaptive.Target(8_000_000) == 6_000_000);
sparseAdaptive.Observe(new QuicSendStatistics(396, 16));
Check(sparseAdaptive.Target(8_000_000) == 6_800_000);
var severeLoss = new QuicBitrateController();
severeLoss.Observe(new QuicSendStatistics(100, 0));
for (ulong i = 1; i <= 5; i++) severeLoss.Observe(new QuicSendStatistics(100 + i * 40, i * 10));
Check(!severeLoss.PreferReliableMedia && severeLoss.Target(8_000_000) < 8_000_000);
severeLoss.Observe(new QuicSendStatistics(340, 60));
Check(severeLoss.PreferReliableMedia);
severeLoss.Observe(new QuicSendStatistics(380, 60));
Check(!severeLoss.PreferReliableMedia);
Check(QuicSendStatistics.FromCounters(100, 8, 3) == new QuicSendStatistics(100, 5));
Check(QuicSendStatistics.FromCounters(100, 2, 7) == new QuicSendStatistics(100, 0));
Check(QuicSendStatistics.FromCounters(10, 20, 3) == new QuicSendStatistics(10, 10));
Check(!new QuicSendStatistics(1, 2).IsValid);
Check(!modeGate.AcceptControl(new Packet("ping-v2", 3, QuicSend: new(2, 1))));
count += await DatagramVideoChecks.Run(includeSockets: args is not ["--core"]);
count += await QuicMediaAttachmentChecks.VerifyBootstrapFallback();
count += await DatagramVideoChecks.VerifySliceLoss();
count += await VideoImpairmentReplay.Check();
count += await VideoImpairmentReplay.Protection(report: false);
count += await ShortcutChecks.Run();
count += await ClipboardChecks.Run();
count += await ClipboardContentChecks.Run();
count += await ClipboardFileChecks.Run();
count += await FileProtocolChecks.Run();
count += await FilePacingChecks.Run();
count += await ConsentChecks.Run();
count += await SessionAgentChecks.Run();
count += await ServiceDesktopChecks.Run();
count += RecoveryChecks.Run();
count += await VideoStallChecks.Run();
count += WorkerRestartChecks.Run();
count += await AudioChecks.Run();
count += await AudioDatagramChecks.Run();
count += AudioDriftChecks.Run();
count += await MicrophoneChecks.Run();
count += AudioSessionChecks.Policies();
count += ConnectionHistoryChecks.Run();
count += ConnectionErrorDetailsChecks.Run();
count += await MetricsChecks.Run();
count += await VideoSettingsChecks.Run();
count += AutomaticVideoQualityChecks.Run();
count += AutomaticQualityNetworkChecks.Run();
count += LocalizationChecks.Run();
count += DisplayChecks.Run();
count += DisplayTopologyChecks.Run();
count += DisplayWindowLayoutChecks.Run();
count += await DisplayVideoChannelChecks.Run();
count += ViewportChecks.Run();
count += await DisplaySwitchChecks.Run();
var invitation = new ConnectionInvitation("192.168.1.2", 48200, new string('A', 64), new string('B', 32));
Check(ConnectionInvitation.Parse(invitation.Encode()) == invitation);
Check(ConnectionInvitation.Parse((invitation with { Host = "::1" }).Encode()).Host == "::1");
Check(!invitation.ToString().Contains(invitation.Token));
foreach (string invalid in new[] { "anything", "https://localhost/", invitation.Encode()+"&token="+invitation.Token, invitation.Encode().Replace("192.168.1.2", "0.0.0.0"), invitation.Encode().Replace("48200", "0"), invitation.Encode().Replace("token=", "other="), invitation.Encode().Replace("fingerprint=", "fingerprint=x"), invitation.Encode()+"#secret" })
{ try { ConnectionInvitation.Parse(invalid); throw new Exception("Invalid invitation accepted"); } catch (FormatException) { Check(true); } }
if (args is ["--core"]) { Console.WriteLine($"PASS {count} protocol/access/media checks (TLS not run)"); return; }
count += await QuicMediaAttachmentChecks.Run();
count += await UnifiedSessionChecks.Run();

using var certificate = SessionCertificate.Create();
var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var server = Task.Run(async () => { using var socket = await listener.AcceptTcpClientAsync(timeout.Token); using var tls = new System.Net.Security.SslStream(socket.GetStream()); await tls.AuthenticateAsServerAsync(certificate); var hello = await Wire.Read(tls, timeout.Token); if (hello.Kind != FullControlProtocol.PinnedRequest || hello.Text != "test-session-secret") throw new Exception("Authentication failed"); await Wire.Write(tls, new Packet(FullControlProtocol.Approved), timeout.Token); var control = await Wire.Read(tls, timeout.Token); var access = new AccessGate(); access.Approve(); if (!access.Accept(control)) throw new Exception("Input rejected"); await Wire.Write(tls, new Packet("fixture-frame", 1, 1, 1, [1, 2, 3, 4]), timeout.Token); });
try
{
    using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint, timeout.Token);
    using var tls = new System.Net.Security.SslStream(client.GetStream(), false, (_, cert, _, _) => cert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256) == certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
    await tls.AuthenticateAsClientAsync("RelaxDesk test"); await Wire.Write(tls, new Packet(FullControlProtocol.PinnedRequest, Text: "test-session-secret"), timeout.Token); Check((await Wire.Read(tls, timeout.Token)).Kind == FullControlProtocol.Approved); await Wire.Write(tls, new Packet("input", 1, Code: 65), timeout.Token); Check((await Wire.Read(tls, timeout.Token)).Data!.Length == 4); await server;
}
catch { await server; throw; }
finally { listener.Stop(); }

// Localization tests: 5 built-in languages, system culture fallback to English, custom user translation files & persistence.
{
    string tempRoot = Path.Combine(Path.GetTempPath(), "relaxdesk-i18n-" + Guid.NewGuid().ToString("N"));
    string userLocales = Path.Combine(tempRoot, "locales");
    string prefFile = Path.Combine(tempRoot, "language.json");
    Directory.CreateDirectory(userLocales);
    try
    {
        var builtin = new LocalizationManager([], null, new CultureInfo("en-US"));
        var codes = builtin.AvailableLanguages.Select(l => l.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(codes.Count == 5 && codes.Contains("en") && codes.Contains("zh-CN") && codes.Contains("es") && codes.Contains("ja") && codes.Contains("fr"));

        // First-launch system culture matching & fallback to English when unmatched
        Check(new LocalizationManager([], null, new CultureInfo("zh-CN")).CurrentLanguageCode == "zh-CN");
        Check(new LocalizationManager([], null, new CultureInfo("zh-TW")).CurrentLanguageCode == "zh-CN");
        Check(new LocalizationManager([], null, new CultureInfo("ja-JP")).CurrentLanguageCode == "ja");
        Check(new LocalizationManager([], null, new CultureInfo("es-MX")).CurrentLanguageCode == "es");
        Check(new LocalizationManager([], null, new CultureInfo("fr-CA")).CurrentLanguageCode == "fr");
        Check(new LocalizationManager([], null, new CultureInfo("ar-SA")).CurrentLanguageCode == "en");

        // User-added custom translation file (new language + partial keys fallback to English + malformed file ignored)
        File.WriteAllText(Path.Combine(userLocales, "de.json"), """
            {
              "code": "de",
              "displayName": "Deutsch",
              "strings": {
                "Common.Cancel": "Abbrechen"
              }
            }
            """);
        File.WriteAllText(Path.Combine(userLocales, "broken.json"), "{ not valid json");
        var withCustom = new LocalizationManager([userLocales], prefFile, new CultureInfo("de-DE"));
        Check(withCustom.CurrentLanguageCode == "de");
        Check(withCustom.Get("Common.Cancel") == "Abbrechen");
        Check(withCustom.Get("Host.StartSharing") == "Start Sharing"); // fallback to English

        // Persistence across restart
        Check(withCustom.SetLanguage("ja"));
        var restarted = new LocalizationManager([userLocales], prefFile, new CultureInfo("en-US"));
        Check(restarted.CurrentLanguageCode == "ja");
        Check(restarted.Get("Host.StartSharing") == "共有を開始");
    }
    finally
    {
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
    }
}

Console.WriteLine($"PASS {count} protocol/access/TLS/localization integration checks");

namespace RelaxDesk.Tests
{
    sealed class CountingWireStream : MemoryStream
    {
        public int Writes { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
