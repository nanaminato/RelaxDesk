using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Media;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Host.Verification;

// Loopback-only. The worker fixture sends synthetic frames and records input
// revisions without submitting input to Windows or using installed service state.
internal static class LockedConsoleTransportContract
{
    internal static async Task Run(bool quic)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var identity = new HostMediaIdentity();
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        const string user = "locked_console_fixture";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var verifier = PasswordVerifier.Create(user, password);
        string pin = identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var display = new WindowsDisplaySelection(
            [new("fixture", new(0,0,64,48), 0,96,96,true,false,new string('A',64))], "fixture");
        Guid grant = Guid.NewGuid();
        using var ownerIdentity = WindowsIdentity.GetCurrent();
        string owner = ownerIdentity.User!.Value;
        using var inputServer = LocalAgentPipe.CreateAdminServer(grant, owner);
        using var desktopServer = LocalAgentPipe.CreateDesktopServer(grant, owner);
        var received = new ConcurrentQueue<long>();
        var lockedInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ordinaryInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int unlocked = 0;
        Task readInputs = InputPeer();
        Task sendFrames = DesktopPeer();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Serve();
        using var viewer = new SessionClient { Network = quic ? NetworkMode.Auto : NetworkMode.Tcp,
            ConnectQuic = quic ? WindowsQuicDatagrams.Connect : null,
            RequestQuicAttachments = quic, RequestQuicControl = quic, RequestQuicFile = quic,
            OpenDeviceKey = () => ECDsa.Create(device.ExportParameters(true)) };
        bool completed = false;
        try
        {
            await viewer.ConnectWithPassword("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                pin, user, password, (_,_) => Task.FromResult(false), ct);
            Require(viewer.Features.Length == 0 && viewer.Data is null && viewer.ClipboardData is null &&
                viewer.AudioData is null, "Unexpected side channel on locked connection");
            Require(viewer.Video.TransportName == (quic ? "UDP" : "TCP/TLS"), "Unexpected locked video transport");
            var topology = new DisplayViewerSession(viewer.DisplayState!, true);
            long sequence = 0;
            Task Move(long generation) => Wire.Write(viewer.Control, InputProtocol.Encode(new("move"), ++sequence, generation), ct);
            Task Confirm(string kind, long generation) => Wire.Write(viewer.Control, new(kind, ++sequence, DisplayGeneration: generation), ct);

            await Move(1);
            var first = await viewer.Video.Read(ct);
            Require(first.DisplayGeneration == 1 && first.KeyFrame && topology.AcceptFrame(first) &&
                Decode(first).All(pixel => pixel == 0) && topology.Presented(1), "Locked frame missing");
            await Confirm("display-ready-v2", 1);
            await Move(1);
            await lockedInput.Task.WaitAsync(ct);
            var change = await SessionControl.Read(viewer.Control, ct);
            Require(change.Kind == "display-topology-v2" && change.DisplayState?.Generation == 2, "Unlock topology missing");
            topology.ReceiveTopology(change.DisplayState!);
            await Move(1);
            await Confirm("display-configured-v2", 2);
            await Move(2);
            while (true)
            {
                var frame = await viewer.Video.Read(ct);
                if (!topology.AcceptFrame(frame)) continue;
                Require(frame.KeyFrame && Decode(frame).Any(pixel => pixel != 0) &&
                    topology.Presented(2), "Unlocked keyframe missing");
                break;
            }
            await Confirm("display-ready-v2", 2);
            await Move(1);
            await Move(2);
            await ordinaryInput.Task.WaitAsync(ct);
            Require(received.SequenceEqual([1L, 2L]), "Unconfirmed or stale input reached the worker");
            completed = true;
            Console.WriteLine("PASS production Host TLS media and real worker pipes: same-account recovery, decoded lock and unlock frames, and authorized input on both epochs; simulated WTS, desktop and input");
        }
        finally
        {
            viewer.Dispose();
            if (!completed) await deadline.CancelAsync();
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                await deadline.CancelAsync();
                foreach (Task peer in new[] { readInputs, sendFrames })
                    try { await peer; } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        async Task Serve()
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = identity.Certificate }, ct);
            var hello = await Wire.Read(tls, ct, 16 * 1024);
            HostConnection.ValidateRequest(hello);
            bool valid = verifier.Verify(hello.Text, hello.Data);
            if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
            Require(valid && hello.DeviceKey is not null, "Fixture requires password and device proof");
            _ = await HostConnection.VerifyDeviceIdentity(tls, identity.Certificate, hello.DeviceKey!, ct);
            var requester = new SessionAgentIdentity(owner, 2, Environment.ProcessId);
            var challenge = new LockedConsoleChallenge(requester, hello.DeviceKey!, pin, TimeProvider.System);
            await Wire.Write(tls, new(FullControlProtocol.LockedConsoleChallenge, Data: challenge.Nonce), ct);
            var proof = await Wire.Read(tls, ct, 2048);
            Require(proof.Kind == FullControlProtocol.LockedConsoleProof && proof.Data is { Length: 64 } &&
                challenge.TryVerify(requester, proof.Data, fingerprint => fingerprint == DeviceIdentity.Fingerprint(device)),
                "Invalid locked console proof");
            uint? console = 1;
            int connectionState = 4;
            var platform = new LockedConsoleRecovery.Platform(() => console, _ => owner,
                id => id == requester.SessionId ? connectionState : 1, _ => false,
                (source, destination) =>
                {
                    Require(source == requester.SessionId && destination == 1, "Unexpected console route");
                    console = null;
                },
                _ =>
                {
                    console = requester.SessionId;
                    connectionState = 0;
                    return Task.CompletedTask;
                });
            await LockedConsoleRecovery.Recover(requester, platform, () => true, () => {}, ct);
            await using var input = await AdminInputConnection.Accept(inputServer, grant, Environment.ProcessId, ct);
            await desktopServer.WaitForConnectionAsync(ct);
            input.Desktop = await ServiceDesktopConnection.Initialize(desktopServer, grant, display.Device, input.FailDesktop, true, ct);
            input.LockedConsole = true;
            await VideoHostSession.Run(listener, socket, tls, identity, hello with { Data = null, Text = null },
                "test-deflate", ct, elevated: input, testDisplay: display);
        }

        async Task InputPeer()
        {
            using var pipe = await LocalAgentPipe.ConnectAdmin(grant, ct);
            await Wire.Write(pipe, new(AdminInputChannel.Ready, Origin: grant.ToString("N")), ct);
            await AdminInputChannel.Run(pipe, grant, _ => throw new IOException("Unbound fixture input"), () => {}, ct,
                _ => {}, (_, epoch) =>
                {
                    received.Enqueue(epoch);
                    switch (epoch)
                    {
                        case 1:
                            Interlocked.Exchange(ref unlocked, 1);
                            lockedInput.TrySetResult();
                            break;
                        case 2:
                            ordinaryInput.TrySetResult();
                            break;
                    }
                });
        }

        async Task DesktopPeer()
        {
            using var pipe = await LocalAgentPipe.ConnectDesktop(grant, ct);
            while (true)
            {
                var request = await Wire.Read(pipe, ct, 2048);
                var frame = Volatile.Read(ref unlocked) == 0
                    ? new ServiceDesktopFrame(request.Sequence, 1, ServiceDesktopKind.Secure, 64, 48, new byte[64 * 48 * 4])
                    : new ServiceDesktopFrame(request.Sequence, 2, ServiceDesktopKind.Default, 0, 0, []);
                await ServiceDesktopProtocol.Write(pipe, frame, ct);
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new IOException(message);
    }

    private static byte[] Decode(MediaFrame frame)
    {
        Require(frame.Codec == MediaCodec.DeflateBgra, "Unexpected fixture codec");
        using var source = new MemoryStream(frame.Data);
        using var decoded = new DeflateStream(source, CompressionMode.Decompress);
        var pixels = new byte[checked(frame.Width * frame.Height * 4)];
        decoded.ReadExactly(pixels);
        Require(decoded.ReadByte() == -1, "Fixture frame contains trailing pixels");
        return pixels;
    }
}
