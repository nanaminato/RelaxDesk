using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

public interface IQuicReliableStreams
{
    void EnableReliableStreams();
    ValueTask<Stream> OpenReliableStream(CancellationToken cancellation, ushort? priority = null);
    ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation, ushort? priority = null);
}

// Commit the carrier on the authenticated control channel before exposing the
// existing attachment ticket or switching control. Failure keeps TCP available.
public static class QuicAttachment
{
    public const ushort ControlPriority = ushort.MaxValue;
    public const ushort AudioPriority = 32768;
    public const ushort FilePriority = 0;

    private const string Choice = "quic-file-choice-v1";
    private const string Selected = "quic-file-selected-v1";
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(2);

    public static async Task<SslStream?> Select(Stream control, bool host,
        Func<CancellationToken, Task<SslStream>> open, CancellationToken cancellation, string? attachmentKind = null,
        bool allowQuic = true)
    {
        string choice = attachmentKind is null ? Choice : "quic-attachment-choice-v1/" + attachmentKind;
        string selection = attachmentKind is null ? Selected : "quic-attachment-selected-v1/" + attachmentKind;
        SslStream? stream = null;
        try
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(ProbeLimit);
                try { stream = await open(deadline.Token); }
                catch (Exception error) when (!cancellation.IsCancellationRequested && error is
                    (IOException or SocketException or OperationCanceledException or EntryPointNotFoundException or ObjectDisposedException))
                { }
            }
            bool selected;
            if (host)
            {
                selected = ReadChoice(await Wire.Read(control, cancellation, 2048), choice) && stream is not null && allowQuic;
                await Wire.Write(control, new(selection, Code: selected ? 1 : 0), cancellation);
            }
            else
            {
                await Wire.Write(control, new(choice, Code: stream is null ? 0 : 1), cancellation);
                selected = ReadChoice(await Wire.Read(control, cancellation, 2048), selection);
                if (selected && stream is null) throw new AuthenticationException("Host selected unavailable QUIC file stream");
            }
            if (!selected) return null;
            var result = stream;
            stream = null;
            return result;
        }
        finally { stream?.Dispose(); }
    }

    private static bool ReadChoice(Packet packet, string kind)
    {
        if (packet.Code is not (0 or 1) || packet != new Packet(kind, Code: packet.Code))
            throw new AuthenticationException("Invalid QUIC file selection");
        return packet.Code == 1;
    }
}
