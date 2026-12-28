using System.Buffers.Binary;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Core.Transport;

public enum NetworkMode { Auto = 1, Tcp = 2, Udp = 3 }

public interface IQuicDatagrams : IDisposable
{
    Task<int> WaitForBudget(CancellationToken cancellation);
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation);
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation);
}

public static class QuicDatagramAttachment
{
    private const uint Request = 0x31425152; // RQB1
    private const uint Confirmation = 0x31435152; // RQC1
    public static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(3);

    public static Task<int> Connect(IQuicDatagrams quic, string ticket, CancellationToken cancellation) =>
        Connect(quic, ticket, cancellation, null);

    internal static async Task<int> Connect(IQuicDatagrams quic, string ticket, CancellationToken cancellation, RelayProbe? relay)
    {
        relay?.Enter("handshake");
        byte[] request = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(request, Request);
        int capacity = await quic.WaitForBudget(cancellation);
        if (!ValidBudget(capacity)) throw new AuthenticationException("Local QUIC datagram budget rejected");
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), capacity);
        ReadOnlyMemory<byte> response;
        try
        {
            if (ticket.Length != 64 ||
                Convert.FromHexString(ticket.AsSpan(), request.AsSpan(8), out _, out _) != System.Buffers.OperationStatus.Done)
                throw new AuthenticationException("QUIC datagram ticket has an invalid format");
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                relay?.Enter("request");
                await quic.SendAsync(request, cancellation);
                relay?.Enter("confirmation");
                if (relay is null || relay.Retries == MaxRetries)
                {
                    response = await quic.ReceiveAsync(cancellation);
                    break;
                }
                using var retry = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                retry.CancelAfter(250 << relay.Retries);
                try
                {
                    response = await quic.ReceiveAsync(retry.Token);
                    break;
                }
                catch (OperationCanceledException) when (retry.IsCancellationRequested && !cancellation.IsCancellationRequested)
                {
                    relay.Retries++;
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(request); }
        if (response.Length != 8 || BinaryPrimitives.ReadUInt32LittleEndian(response.Span) != Confirmation)
            throw new AuthenticationException("QUIC datagram attachment rejected");
        int selected = BinaryPrimitives.ReadInt32LittleEndian(response.Span[4..]);
        if (!ValidBudget(selected) || selected > capacity) throw new AuthenticationException("QUIC datagram budget rejected");
        if (relay is not null) relay.PendingConfirmations = relay.Retries;
        return selected;
    }

    public static Task<int> Accept(IQuicDatagrams quic, SessionTicket ticket, CancellationToken cancellation) =>
        Accept(quic, ticket, cancellation, null);

    internal static async Task<int> Accept(IQuicDatagrams quic, SessionTicket ticket, CancellationToken cancellation, RelayProbe? relay)
    {
        relay?.Enter("handshake");
        int capacity = await quic.WaitForBudget(cancellation);
        if (!ValidBudget(capacity)) throw new AuthenticationException("Local QUIC datagram budget rejected");
        relay?.Enter("request");
        var message = await quic.ReceiveAsync(cancellation);
        if (message.Length != 40 || BinaryPrimitives.ReadUInt32LittleEndian(message.Span) != Request)
            throw new AuthenticationException("QUIC datagram attachment rejected");
        int requested = BinaryPrimitives.ReadInt32LittleEndian(message.Span[4..]);
        if (!ValidBudget(requested) || !ticket.Consume(Convert.ToHexString(message.Span[8..]), DateTimeOffset.UtcNow))
            throw new AuthenticationException("QUIC datagram ticket rejected");
        int selected = Math.Min(requested, capacity);
        byte[] response = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(response, Confirmation);
        BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), selected);
        relay?.Enter("confirmation");
        await quic.SendAsync(response, cancellation);
        relay?.RecordBinding(quic, ticket, requested, response);
        return selected;
    }

    private const int MaxRetries = 2;

    // Per offer. The binding and its retry window never outlive this pinned QUIC connection.
    internal sealed class RelayProbe(long attempt)
    {
        private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
        private string _stage = "register";
        internal int PendingConfirmations { get; set; }
        private sealed record Binding(IQuicDatagrams Channel, SessionTicket Ticket, int Requested, byte[] Response);
        private Binding? _binding;

        internal void RecordBinding(IQuicDatagrams channel, SessionTicket ticket, int requested, byte[] response) =>
            _binding = new(channel, ticket, requested, response);

        internal int Retries { get; set; }
        internal void Enter(string stage) => _stage = stage;
        internal string Report(string result) =>
            $"relay_quic stage={_stage} result={result} attempt={attempt} retries={Retries} elapsed_ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds}";

        // Only the existing authenticated Control result ends the Host wait. An identical
        // datagram can recover a lost confirmation, but never consumes a second ticket.
        internal async Task RepeatConfirmation(Task result, CancellationToken cancellation)
        {
            var binding = Interlocked.Exchange(ref _binding, null);
            if (binding is null || result.IsCompleted) return;
            byte[] expected = new byte[40];
            BinaryPrimitives.WriteUInt32LittleEndian(expected, Request);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(4), binding.Requested);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            try
            {
                Convert.FromHexString(binding.Ticket.Value, expected.AsSpan(8), out _, out _);
                while (Retries < MaxRetries && !result.IsCompleted)
                {
                    var read = binding.Channel.ReceiveAsync(stop.Token).AsTask();
                    if (await Task.WhenAny(result, read) == result) stop.Cancel();
                    var duplicate = await read; // Drain the native reader before releasing the candidate.
                    if (result.IsCompleted || !CryptographicOperations.FixedTimeEquals(expected, duplicate.Span)) break;
                    await binding.Channel.SendAsync(binding.Response, stop.Token);
                    Retries++;
                }
            }
            catch (Exception error) when (Recoverable(error)) { } // Preserve the original successful bind.
            finally { CryptographicOperations.ZeroMemory(expected); }
        }

        // A late matching confirmation may arrive after media. Never hide malformed media.
        internal async ValueTask<ReadOnlyMemory<byte>> ReceiveVideo(IQuicDatagrams quic, int budget, CancellationToken ct)
        {
            while (true)
            {
                var data = await quic.ReceiveAsync(ct);
                if (PendingConfirmations == 0 || data.Length != 8 || BinaryPrimitives.ReadUInt32LittleEndian(data.Span) != Confirmation ||
                    BinaryPrimitives.ReadInt32LittleEndian(data.Span[4..]) != budget) return data;
                PendingConfirmations--;
            }
        }
    }

    public static bool ValidBudget(int value) => value is >= QuicMediaAttachment.MinDatagramBytes and <= QuicMediaAttachment.MaxDatagramBytes;
    public static bool Recoverable(Exception error) => error is IOException or AuthenticationException or OperationCanceledException
        or DllNotFoundException or EntryPointNotFoundException or System.Net.Sockets.SocketException;
}
