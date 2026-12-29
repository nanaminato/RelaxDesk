#if WINDOWS
using System.Net;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

internal static class WindowsNativeQuicStreams
{
    // A wedged native callback can also block cancellation and stream disposal.
    public static Task Run() => Task.Run(RunLoopback).WaitAsync(TimeSpan.FromSeconds(30));

    private static async Task RunLoopback()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var certificate = SessionCertificate.CreateWithPkcs12(out byte[] pfx, out byte[] password);
        try
        {
            using var host = WindowsQuicDatagrams.ReadTlsProvider() == QuicTlsProvider.OpenSsl
                ? WindowsQuicDatagrams.ListenWithPkcs12(IPAddress.Loopback, certificate, pfx, password)
                : WindowsQuicDatagrams.Listen(IPAddress.Loopback, certificate);
            using var viewer = WindowsQuicDatagrams.Connect(new(IPAddress.Loopback, host.Port), certificate);
            await Task.WhenAll(host.WaitForBudget(ct), viewer.WaitForBudget(ct));
            host.EnableReliableStreams();
            using var file = await viewer.OpenReliableStream(ct);
            await file.WriteAsync(new byte[] { 1 }, ct);
            using var filePeer = await host.AcceptReliableStream(ct);
            byte[] marker = new byte[1];
            await filePeer.ReadExactlyAsync(marker, ct);
            if (marker[0] != 1) throw new IOException("Wrong native file stream");
            byte[] payload = RandomNumberGenerator.GetBytes(1024 * 1024);
            var upload = file.WriteAsync(payload, ct).AsTask();
            if (await Task.WhenAny(upload, Task.Delay(150, ct)) == upload)
                throw new IOException("Native reliable file stream did not observe backpressure");

            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(2));
            var fast = bounded.Token;
            using var control = await viewer.OpenReliableStream(fast, QuicAttachment.ControlPriority);
            await Wire.Write(control, new("ping-v2", 1), fast);
            using var controlPeer = await host.AcceptReliableStream(fast, QuicAttachment.ControlPriority);
            if (await Wire.Read(controlPeer, fast) != new Packet("ping-v2", 1)) throw new IOException("Native control crossed channels");
            await Wire.Write(controlPeer, new("pong-v2", 1), fast);
            if (await Wire.Read(control, fast) != new Packet("pong-v2", 1)) throw new IOException("Native control did not respond");
            await host.SendAsync(new byte[] { 42 }, fast);
            if (!(await viewer.ReceiveAsync(fast)).Span.SequenceEqual(new byte[] { 42 }))
                throw new IOException("DATAGRAM did not arrive alongside reliable streams");
            if (upload.IsCompleted) throw new IOException("Concurrent checks happened after the file stream drained");

            byte[] received = new byte[payload.Length];
            await filePeer.ReadExactlyAsync(received, ct);
            await upload;
            if (!payload.AsSpan().SequenceEqual(received)) throw new IOException("Native reliable stream changed the file payload");
            await CheckDuplexControl(control, controlPeer, host, viewer, ct);
            using (var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var waiting = controlPeer.ReadAsync(marker, cancelRead.Token).AsTask();
                if (waiting.IsCompleted) throw new IOException("Idle QUIC stream read completed unexpectedly");
                cancelRead.Cancel();
                try
                {
                    await waiting.WaitAsync(ct);
                    throw new IOException("Canceled QUIC stream read completed successfully");
                }
                catch (OperationCanceledException) when (cancelRead.IsCancellationRequested && !ct.IsCancellationRequested) { }
            }

            var rearmed = controlPeer.ReadAsync(marker, ct).AsTask();
            await control.WriteAsync(new byte[] { 77 }, ct);
            if (await rearmed != 1 || marker[0] != 77) throw new IOException("Canceled QUIC wait left a stale registration");

            var locallyClosed = filePeer.ReadAsync(new byte[1], ct).AsTask();
            filePeer.Dispose();
            try
            {
                await locallyClosed;
                throw new IOException("Disposing a QUIC stream did not interrupt its pending read");
            }
            catch (ObjectDisposedException) { }

            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stopped.CancelAfter(TimeSpan.FromSeconds(2));
            int afterTeardown = 0;
            var blockedDuringShutdown = controlPeer.ReadAsync(marker, stopped.Token).AsTask();
            viewer.Dispose();
            try { afterTeardown = await blockedDuringShutdown; }
            catch (IOException) { }
            if (afterTeardown != 0) throw new IOException("Stream delivered data after teardown");
            Console.WriteLine("PASS pinned Windows MsQuic DATAGRAM and two reliable streams share one connection; pong and DATAGRAM arrive while file flow is blocked; pending reads wake on cancellation, rearm, disposal and connection shutdown");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static async Task CheckDuplexControl(Stream control, Stream peer, WindowsQuicDatagrams host,
        WindowsQuicDatagrams viewer, CancellationToken ct)
    {
        const int messages = 2048;
        async Task Send(Stream output, byte tag)
        {
            byte[] message = new byte[128];
            message[0] = tag;
            for (int i = 0; i < messages; i++)
            {
                BitConverter.TryWriteBytes(message.AsSpan(1), i);
                await output.WriteAsync(message, ct);
                if (output == peer && i == messages / 2)
                    await host.SendVideoWithStallLimitAsync(new byte[] { 93 }, ct);
            }
        }

        async Task Receive(Stream input, byte tag)
        {
            byte[] message = new byte[128];
            for (int i = 0; i < messages; i++)
            {
                await input.ReadExactlyAsync(message, ct);
                if (message[0] != tag || BitConverter.ToInt32(message, 1) != i)
                    throw new IOException("Out-of-order or corrupt duplex QUIC control message");
            }
        }

        var video = viewer.ReceiveAsync(ct).AsTask();
        await Task.WhenAll(Receive(control, 2), Receive(peer, 1), Send(control, 1), Send(peer, 2), video);
        if (!(await video).Span.SequenceEqual(new byte[] { 93 }))
            throw new IOException("Video datagram lost during bidirectional control traffic");
        Console.WriteLine($"PASS native QUIC duplex control delivered {messages} messages each way alongside video");
    }
}
#endif
