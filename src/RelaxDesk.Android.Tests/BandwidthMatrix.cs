using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

// Two connections. The local model adds deterministic application delays.
// The NetLab modes measure a real kernel hop, with or without file ACKs.
internal static class BandwidthMatrix
{
    sealed class Link(int mbps, int rtt, int retryEvery)
    {
        readonly Lock sync = new();
        readonly Stopwatch clock = Stopwatch.StartNew();
        double finish;
        int frames;
        public int Retries { get; private set; }
        public async Task Shape(int bytes)
        {
            double delay;
            lock (sync)
            {
                double now = clock.Elapsed.TotalMilliseconds;
                finish = Math.Max(now, finish) + bytes * .008 / mbps;
                delay = finish - now;
                if (retryEvery > 0 && ++frames % retryEvery == 0) { delay += rtt; Retries++; }
            }
            if (delay >= 1) await Task.Delay(TimeSpan.FromMilliseconds(delay));
        }
    }

    static async Task<(TcpClient Client, TcpClient Peer)> Connect()
    {
        if (NetLabHop.Enabled) return await NetLabHop.Pair(CancellationToken.None);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var peer = await listener.AcceptTcpClientAsync();
        peer.NoDelay = true;
        return (client, peer);
    }

    static double P95(List<double> samples) => samples.Order().ElementAt((int)Math.Ceiling(samples.Count * .95) - 1);

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint milliseconds);
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint milliseconds);

    public static async Task Run(bool windowed = false)
    {
        bool highResolution = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        try { await RunProfiles(windowed); }
        finally { if (highResolution) timeEndPeriod(1); }
    }

    static async Task RunProfiles(bool windowed)
    {
        if (NetLabHop.Enabled)
        {
            Console.WriteLine(windowed ? "file=FileDataProtocol" : "file=raw");
            Console.WriteLine("Mbps,netem_rtt_ms,loss_percent,artificial_retries,samples,queue_p95_ms,idle_p95_ms,loaded_p95_ms,delta_ms,file_Mbps,budget_Bps");
            static int Read(string key) => int.Parse(Environment.GetEnvironmentVariable("RD_LAB_" + key)!,
                System.Globalization.CultureInfo.InvariantCulture);
            await Measure(Read("RATE"), 2 * Read("DELAY"), Read("LOSS"), windowed);
            return;
        }
        if (windowed) throw new InvalidOperationException("Requires NetLab");
        Console.WriteLine("Mbps,model_rtt_ms,retry_every,retries,samples,queue_p95_ms,idle_p95_ms,loaded_p95_ms,delta_ms,file_Mbps,budget_Bps");
        foreach (int mbps in new[] { 1, 2, 5, 20, 100, 500 })
            foreach ((int rtt, int loss) in new[] { (8, 0), (60, 100) })
                await Measure(mbps, rtt, loss);
    }

    static async Task Measure(int mbps, int rtt, int retryEvery, bool windowed = false)
    {
        var (control, echo) = await Connect();
        var (file, sink) = await Connect();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = lifetime.Token;
        var link = new Link(mbps, rtt, retryEvery);
        var qos = new BandwidthCoordinator();
        qos.SetPath(true, true, false);
        var input = new OutgoingControlQueue();
        var pings = new List<double>();
        var queues = new List<double>();
        long delivered = 0;
        string id = Guid.NewGuid().ToString("N");
        Task receiver = Task.Run(async () =>
        {
            if (windowed)
            {
                long offset = 0;
                int count = 0;
                while (true)
                {
                    var packet = await FileDataProtocol.Read(sink.GetStream(), token);
                    if (packet.Kind == "cancel") return;
                    if (packet.Id != id || packet.Kind != "chunk" || packet.Offset != offset)
                        throw new InvalidDataException("Unexpected file packet");
                    offset += packet.Data!.Length;
                    Interlocked.Add(ref delivered, packet.Data.Length);
                    if (FileTransferWindow.NeedsAck(++count, false))
                        await FileDataProtocol.Write(sink.GetStream(), new("progress", id, count, Offset: offset), token);
                }
            }
            byte[] buffer = new byte[65536];
            int n;
            while ((n = await sink.GetStream().ReadAsync(buffer, token)) > 0)
            {
                Interlocked.Add(ref delivered, n);
                qos.Delivered(n, 0);
            }
        });
        int warmup = NetLabHop.Enabled ? 64 : rtt == 8 ? 240 : 80;
        Task responder = Task.Run(async () =>
        {
            byte[] frame = new byte[64];
            for (int i = 0; i < 120 + warmup; i++)
            {
                await echo.GetStream().ReadExactlyAsync(frame, token);
                if (!NetLabHop.Enabled) await Task.Delay(rtt, token);
                await echo.GetStream().WriteAsync(frame, token);
            }
        });
        async Task Ping(int samples)
        {
            byte[] frame = new byte[64];
            await using var reader = input.ReadAllAsync(token).GetAsyncEnumerator();
            for (int i = 0; i < samples; i++)
            {
                var pending = reader.MoveNextAsync();
                var queuedAt = Stopwatch.GetTimestamp();
                if (!input.TryWrite(new Packet("ping-v2", Sequence: i + 1)) || !await pending)
                    throw new InvalidOperationException();
                var timer = Stopwatch.StartNew();
                await qos.Send(SendPriority.Control, 64, async () =>
                {
                    queues.Add(Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                    if (!NetLabHop.Enabled) await link.Shape(64);
                    await control.GetStream().WriteAsync(frame, token);
                }, token);
                await control.GetStream().ReadExactlyAsync(frame, token);
                pings.Add(timer.Elapsed.TotalMilliseconds);
                qos.ObserveControl(queues[^1], input.Depth, pings[^1]);
                await Task.Delay(15, token);
            }
        }
        await Ping(24);
        double baseline = P95(pings);
        queues.Clear();
        pings.Clear();
        int stop = 0;
        var timer = Stopwatch.StartNew();
        var upload = Task.Run(async () =>
        {
            byte[] payload = new byte[65536];
            var window = new FileTransferWindow();
            long sent = 0, confirmed = 0;
            int chunks = 0;
            // End on an ACK boundary, then drain all outstanding batches.
            while (Volatile.Read(ref stop) == 0 || windowed && chunks % FileTransferWindow.Batch != 0)
            {
                int n = qos.ChunkBytes;
                await qos.Send(SendPriority.File, n, async () =>
                {
                    if (!NetLabHop.Enabled) await link.Shape(n);
                    if (windowed)
                        await FileDataProtocol.Write(file.GetStream(), new("chunk", id, ++chunks, Offset: sent, Data: payload[..n]), token);
                    else
                        await file.GetStream().WriteAsync(payload.AsMemory(0, n), token);
                }, token);
                if (windowed)
                {
                    sent += n;
                    window.Sent(sent, false);
                    while (window.Full) await Confirm();
                }
            }
            if (windowed)
            {
                while (window.Pending) await Confirm();
                await FileDataProtocol.Write(file.GetStream(), new("cancel", id, ++chunks), token);
            }
            file.Client.Shutdown(SocketShutdown.Send);

            async Task Confirm()
            {
                var ack = await FileDataProtocol.Read(file.GetStream(), token);
                if (ack.Id != id) throw new InvalidDataException("Unexpected file acknowledgement");
                window.Confirm(ack);
                qos.Delivered(ack.Offset - confirmed, 0);
                confirmed = ack.Offset;
            }
        });
        await Ping(warmup);
        queues.Clear();
        pings.Clear();
        Interlocked.Exchange(ref delivered, 0);
        timer.Restart();
        await Ping(96);
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(upload, receiver, responder);
        timer.Stop();
        Console.WriteLine(FormattableString.Invariant(
            $"{mbps},{rtt},{retryEvery},{link.Retries},{queues.Count},{P95(queues):F3},{baseline:F2},{P95(pings):F2},{P95(pings)-baseline:F2},{delivered * 8e-6 / timer.Elapsed.TotalSeconds:F3},{qos.Snapshot.Budget}"));
        control.Dispose();
        echo.Dispose();
        file.Dispose();
        sink.Dispose();
    }
}
