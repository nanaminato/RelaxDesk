using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile;

internal static class ManualClipboardChecks
{
    public static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var local = new TcpClient();
        await local.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        using var remote = await listener.AcceptTcpClientAsync(limit.Token);
        using var a = new ManualTextClipboard();
        using var b = new ManualTextClipboard();
        if (a.Send("before approval")) throw new InvalidOperationException();
        ClipboardContentSession Open(TcpClient socket, ManualTextClipboard store)
        {
            var gate = new AccessGate();
            gate.Approve(SessionCapabilities.All);
            return new(socket.GetStream(), () => store, gate, limit.Token, pollMilliseconds: 20, receiveFiles: false);
        }
        await using var left = Open(local, a);
        await using var right = Open(remote, b);
        while (!a.Send("Android → Host")) await Task.Delay(10, limit.Token);
        while (b.Received != "Android → Host") await Task.Delay(10, limit.Token);
        if (a.Received != null || !b.Send("Host → Android")) throw new InvalidOperationException();
        while (a.Received != "Host → Android") await Task.Delay(10, limit.Token);
        if (b.Received != null) throw new InvalidOperationException();
        limit.Cancel();
        await Task.WhenAll(left.Completion, right.Completion).WaitAsync(TimeSpan.FromSeconds(3));
        if (a.Received != null || a.Send("after close")) throw new InvalidOperationException();
        Console.WriteLine("PASS manual clipboard bidirectional text, no echo and cleanup");
    }
}
