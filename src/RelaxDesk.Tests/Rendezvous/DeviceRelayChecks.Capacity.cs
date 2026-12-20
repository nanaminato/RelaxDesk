using System.Diagnostics;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    private sealed record LoadChannel(SslStream Host, SslStream Viewer);
    private sealed record LoadSession(LoadChannel Control, LoadChannel Video);
    private sealed record WindowResult(int session, int blocks, List<double> controlMs);

    private static async Task RunCapacity(DeviceDirectorySettings settings, Func<SocketsHttpHandler> handler,
        int count, int seconds, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var ct = stop.Token;
        using var sockets = new HttpMessageInvoker(handler());
        using var wire = new HttpClient(handler()) { BaseAddress = settings.Origin };
        using var directory = new DeviceDirectoryClient(settings.Origin, settings.ServerId, handler());
        using var certificate = SessionCertificate.Create();
        string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var owned = new Stack<IDisposable>();
        var monitors = new List<Task>();
        var sessions = new List<LoadSession>();
        int renewals = 0;
        try
        {
            // Four independent Viewer grants per Host. Pace upgrades within the real per-source limiter.
            while (sessions.Count < count)
            {
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setup.CancelAfter(TimeSpan.FromSeconds(10));
                var key = Own(ECDsa.Create(ECCurve.NamedCurves.nistP256));
                string device = (await directory.Register(key, pin, setup.Token))?.DeviceId
                    ?? throw new IOException("Host registration failed");
                string token = (await directory.AuthorizeRelayHost(key, setup.Token))?.RelayToken
                    ?? throw new IOException("Host signal authorization failed");
                var signal = Own(await DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.HostSignalPath,
                    token, setup.Token, invoker: sockets));
                for (int i = 0; i < 4 && sessions.Count < count; i++)
                {
                    await Task.Delay(125, setup.Token);
                    using var viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    string group = await CreateGroup(wire, settings, device, DeviceIdentity.Export(viewerKey), setup.Token);
                    sessions.Add(new(await Pair(SessionStreamKind.Control, 1), await Pair(SessionStreamKind.Video, 2)));

                    async Task<LoadChannel> Pair(SessionStreamKind kind, long sequence)
                    {
                        var viewerSocket = Own(await DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.ViewerPath,
                            group, setup.Token, kind, sockets, viewerKey, sequence));
                        byte[] buffer = new byte[1024];
                        var frame = await signal.ReceiveAsync(buffer.AsMemory(), setup.Token);
                        if (frame.MessageType != WebSocketMessageType.Text || !frame.EndOfMessage ||
                            JsonSerializer.Deserialize<DeviceRelayOffer>(buffer.AsSpan(0, frame.Count)) is not { } offer ||
                            offer.Kind != kind) throw new IOException("Unexpected Relay offer");
                        var hostSocket = Own(await DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.HostStreamPath,
                            offer.Ticket, setup.Token, kind, sockets));
                        var host = Own(new SslStream(new RelaySocketStream(hostSocket)));
                        var viewer = Own(new SslStream(new RelaySocketStream(viewerSocket), false,
                            (_, leaf, _, _) => leaf?.GetCertHashString(HashAlgorithmName.SHA256) == pin));
                        await Task.WhenAll(
                            host.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, setup.Token),
                            viewer.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, setup.Token));
                        return new(host, viewer);
                    }
                }
                monitors.Add(WatchSignal(signal));
                monitors.Add(Renew(key, device));
            }

            Console.WriteLine("CAPACITY_READY " + RuntimeInformation.ProcessArchitecture);
            var run = Stopwatch.StartNew();
            for (int window = 1; window <= seconds / 15; window++)
            {
                var clock = Stopwatch.StartNew();
                var work = Task.WhenAll(sessions.Select((session, index) => MeasureSession(session, index, count, clock, ct)));
                var finished = await Task.WhenAny(monitors.Append(work)).WaitAsync(TimeSpan.FromSeconds(25), ct);
                await finished;
                var results = await work;
                Console.WriteLine("CAPACITY_WINDOW " + JsonSerializer.Serialize(new
                {
                    window, seconds = clock.Elapsed.TotalSeconds, results, renewals = Volatile.Read(ref renewals)
                }));
            }
            Console.WriteLine("CAPACITY_DONE " + JsonSerializer.Serialize(new { count, seconds = run.Elapsed.TotalSeconds }));
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(monitors); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { foreach (var resource in owned) resource.Dispose(); }
        }

        T Own<T>(T resource) where T : IDisposable
        {
            owned.Push(resource);
            return resource;
        }

        async Task WatchSignal(ClientWebSocket socket)
        {
            await socket.ReceiveAsync(new byte[1].AsMemory(), ct);
            if (!ct.IsCancellationRequested) throw new IOException("Unexpected signal message or disconnect");
        }

        async Task Renew(ECDsa key, string device)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if ((await directory.Heartbeat(key, ct))?.DeviceId != device)
                    throw new IOException("Host lease lost during capacity test");
                Interlocked.Increment(ref renewals);
            }
        }
    }

    private static async Task<WindowResult> MeasureSession(LoadSession session, int index, int count,
        Stopwatch clock, CancellationToken ct)
    {
        var echoes = new List<double>(60);
        var video = Pump(session.Video.Host, session.Video.Viewer, 16384, 16, false);
        var control = Pump(session.Control.Viewer, session.Control.Host, 32, 4, true);
        await Task.WhenAll(video, control);
        return new(index, await video, echoes);

        // Stagger load and skip missed slots. Never hide a stall with a catch-up burst.
        async Task<int> Pump(Stream sender, Stream receiver, int size, int hz, bool echo)
        {
            byte[] payload = RandomNumberGenerator.GetBytes(size);
            byte[] received = new byte[size];
            byte[] ack = new byte[echo ? size : 8];
            int completed = 0;
            double interval = 1000.0 / hz;
            for (int slot = 0; slot < 15 * hz; slot++)
            {
                double due = (slot + (double)index / count) * interval;
                double wait = due - clock.Elapsed.TotalMilliseconds;
                if (wait >= 1) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
                if (clock.Elapsed.TotalMilliseconds >= due + interval) continue;
                BitConverter.TryWriteBytes(payload, (long)slot);
                long started = Stopwatch.GetTimestamp();
                await sender.WriteAsync(payload.AsMemory(), ct);
                await receiver.ReadExactlyAsync(received.AsMemory(), ct);
                if (!payload.AsSpan().SequenceEqual(received)) throw new IOException("Corrupt Relay payload");
                await receiver.WriteAsync(received.AsMemory(0, ack.Length), ct);
                await sender.ReadExactlyAsync(ack.AsMemory(), ct);
                if (!payload.AsSpan(0, ack.Length).SequenceEqual(ack)) throw new IOException("Invalid Relay acknowledgement");
                if (echo) echoes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                completed++;
            }
            while (clock.Elapsed.TotalSeconds < 15)
                await Task.Delay(Math.Max(1, 15000 - (int)clock.Elapsed.TotalMilliseconds), ct);
            return completed;
        }
    }
}
