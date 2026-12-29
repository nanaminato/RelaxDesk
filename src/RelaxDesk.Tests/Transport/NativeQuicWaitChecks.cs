using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static class NativeQuicWaitChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static async Task Run()
    {
        await CheckDuplexWait(readFirst: true);
        await CheckDuplexWait(readFirst: false);
        Console.WriteLine("PASS native QUIC callbacks complete during opposite-direction wait registration");
    }

    private static async Task CheckDuplexWait(bool readFirst)
    {
        // ReliableStream::Wait takes the same native gate held throughout a readiness
        // callback. Bound the wait so a lock inversion fails instead of hanging CI.
        using var gate = new SemaphoreSlim(1, 1);
        using var registering = new ManualResetEventSlim();
        NativeQuicReadyCallback? notify = null;
        nint context = 0;
        bool readable = false, writable = false;
        int Arm(SafeFileHandle handle, int direction, NativeQuicReadyCallback? callback, nint state)
        {
            if (callback is null) return 0;
            if ((direction == 0) == readFirst)
            {
                notify = callback;
                context = state;
                return 0;
            }

            registering.Set();
            if (!gate.Wait(Timeout))
                throw new TimeoutException("QUIC callback blocked by opposite-direction wait registration");
            gate.Release();
            if (readFirst) writable = true;
            else readable = true;
            return 1;
        }

        using var stream = new NativeQuicStream<SafeFileHandle>(new SafeFileHandle(),
            (_, data, _) => { if (!readable) return 0; data[0] = 42; return 1; },
            (_, _, _) => writable ? 1 : 0, Arm);
        byte[] received = new byte[1];
        Task Transfer(bool read) => read
            ? stream.ReadExactlyAsync(received).AsTask()
            : stream.WriteAsync(new byte[] { 7 }).AsTask();

        var first = Transfer(readFirst);
        if (notify is null || first.IsCompleted) throw new IOException("First QUIC wait was not armed");
        gate.Wait();
        var second = Task.Run(() => Transfer(!readFirst));
        try
        {
            if (!registering.Wait(Timeout)) throw new TimeoutException("Second QUIC wait did not start");
            if (readFirst) readable = true;
            else writable = true;
            notify(context);
        }
        finally { gate.Release(); }
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        if (received[0] != 42) throw new IOException("Concurrent QUIC read lost its payload");
    }
}
