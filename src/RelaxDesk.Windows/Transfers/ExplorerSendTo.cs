using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// Local, per-session rendezvous. No network listener and no paths in the
// shortcut, control packets, session log or acknowledgement.
public static class ExplorerSendTo
{
    const int MaxPayload = 256 * 1024;
    static string Name(Guid id) => $"RelaxDesk.SendTo.{id:N}";

    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    public static async Task Submit(Guid id, uint hostPid, string[] files, CancellationToken ct)
    {
        if (files.Length is < 1 or > SendToProtocol.MaximumItems) throw new InvalidDataException();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(files);
        if (payload.Length > MaxPayload) throw new InvalidDataException();
        using var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(2500, ct);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != hostPid)
            throw new UnauthorizedAccessException();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await pipe.WriteAsync(header, ct);
        await pipe.WriteAsync(payload, ct);
        await pipe.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        if (header[0] != 1) throw new IOException("Selection not accepted");
    }

    public static async Task Listen(Guid id, Action ready, Func<string[], Task> offer, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        using var pipe = new NamedPipeServerStream(Name(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        ready();
        while (!ct.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(ct);
            try
            {
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session) || session != process.SessionId)
                    continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                byte[] header = new byte[4];
                await pipe.ReadExactlyAsync(header, timeout.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxPayload) continue;
                byte[] payload = new byte[length];
                await pipe.ReadExactlyAsync(payload, timeout.Token);
                if (JsonSerializer.Deserialize<string[]>(payload) is not { Length: > 0 and <= SendToProtocol.MaximumItems } paths)
                    continue;
                ct.ThrowIfCancellationRequested();
                await offer(paths);
                await pipe.WriteAsync(new byte[] { 1 }, ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                InvalidDataException or OperationCanceledException or ArgumentException or NotSupportedException)
            {
                // A bad or interrupted request must not take down the file session.
            }
            finally { pipe.Disconnect(); }
        }
    }
}
