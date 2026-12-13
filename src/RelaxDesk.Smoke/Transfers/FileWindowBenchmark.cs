using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Smoke.Transfers;

internal static class FileWindowBenchmark
{
    // Delay the return path without serializing independent writes behind each timer.
    static async Task DelayPath(Stream input, Stream output, int milliseconds, CancellationToken ct)
    {
        var queue = Channel.CreateBounded<(byte[] Data, int Size, long Start)>(64);
        async Task Receive()
        {
            try
            {
                while (true)
                {
                    var data = new byte[65536];
                    int count = await input.ReadAsync(data, ct);
                    if (count == 0) break;
                    await queue.Writer.WriteAsync((data, count, Stopwatch.GetTimestamp()), ct);
                }
            }
            finally { queue.Writer.TryComplete(); }
        }
        var reader = Receive();
        try
        {
            await foreach (var block in queue.Reader.ReadAllAsync(ct))
            {
                var wait = TimeSpan.FromMilliseconds(milliseconds) - Stopwatch.GetElapsedTime(block.Start);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                await output.WriteAsync(block.Data.AsMemory(0, block.Size), ct);
            }
        }
        finally { await reader; }
    }

    public static async Task Run(int delay)
    {
        if (delay is < 0 or > 500) throw new ArgumentOutOfRangeException(nameof(delay));
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = stop.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { NoDelay = true };
        using var bridge = new TcpClient { NoDelay = true };
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var downstream = await listener.AcceptTcpClientAsync(ct);
        await bridge.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        downstream.NoDelay = server.NoDelay = true;
        var directory = Directory.CreateTempSubdirectory("rd-window-");
        var root = new WindowsFileRoot(directory.FullName);
        var gate = new AccessGate();
        gate.Approve([SessionCapabilities.FileTransfer]);
        var jobs = new[] {
            downstream.GetStream().CopyToAsync(bridge.GetStream(), ct),
            DelayPath(bridge.GetStream(), downstream.GetStream(), delay, ct),
            new FileTransferServer(root, gate).Run(server.GetStream(), ct)
        };
        try
        {
            await using var files = new FileTransferClient(client.GetStream(), ct, maximumBytesPerSecond: 0);
            var bytes = new byte[8 * 1024 * 1024 + 77];
            new Random(879).NextBytes(bytes);
            var timer = Stopwatch.StartNew();
            await files.Upload("sent.bin", new MemoryStream(bytes), false, ct);
            double upload = timer.Elapsed.TotalSeconds;
            timer.Restart();
            await files.Download("sent.bin", length => root.CreateUpload("received.bin", length, false), ct);
            double download = timer.Elapsed.TotalSeconds;
            if (!File.ReadAllBytes(Path.Combine(directory.FullName, "received.bin")).SequenceEqual(bytes))
                throw new IOException("Round trip mismatch");
            Console.WriteLine($"PASS delay_ms={delay} bytes={bytes.Length} upload_MiB_s={8/upload:F2} download_MiB_s={8/download:F2}");
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(jobs); } catch (Exception e) when (e is IOException or OperationCanceledException) { }
            directory.Delete(true);
        }
    }
}
