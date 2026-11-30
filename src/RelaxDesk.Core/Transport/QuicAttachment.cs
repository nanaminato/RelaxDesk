using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace RelaxDesk.Core;

public interface IQuicReliableStreams
{
    void EnableReliableStreams();
    ValueTask<Stream> OpenReliableStream(CancellationToken cancellation);
    ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation);
}

// Commit the carrier on the authenticated control channel before exposing the
// existing file ticket. An unsuccessful probe leaves that ticket available to TCP.
public static class QuicAttachment
{
    const string Choice = "quic-file-choice-v1";
    const string Selected = "quic-file-selected-v1";
    static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(2);

    public static async Task<SslStream?> Select(Stream control, bool host,
        Func<CancellationToken, Task<SslStream>> open, CancellationToken cancellation, string? attachmentKind = null)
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
                selected = ReadChoice(await Wire.Read(control, cancellation, 2048), choice) && stream is not null;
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

    static bool ReadChoice(Packet packet, string kind)
    {
        if (packet.Code is not (0 or 1) || packet != new Packet(kind, Code: packet.Code))
            throw new AuthenticationException("Invalid QUIC file selection");
        return packet.Code == 1;
    }
}
