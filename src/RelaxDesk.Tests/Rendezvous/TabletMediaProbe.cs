using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

// Shared only by the Windows fixture and the isolated Android test package.
internal static class TabletMediaProbe
{
    internal const int Frames = 16;
    private const int Width = 160, Height = 90;

    internal static async Task Nominate(Stream control, LibjuiceIceVideoPath path, Action<string> log, CancellationToken ct)
    {
        using var candidates = new GlobalCandidates(path);
        if (!await IceVideoProtocol.Exchange(control, candidates, ct, log) ||
            path.SelectedRemote?.Family != AddressFamily.InterNetworkV6)
            throw new IOException("Missing IPv6 peer nomination");
    }

    private sealed class GlobalCandidates(LibjuiceIceVideoPath path) : IIceVideoPath
    {
        public AddressFamilyPreference Preference => AddressFamilyPreference.IPv6Only;
        public IceRemoteCandidate? SelectedRemote => path.SelectedRemote;
        public IPEndPoint LocalProxy => path.LocalProxy;
        public void Dispose() { } // The caller retains the agent for media.
        public async Task<string?> Gather(CancellationToken cancellation) =>
            GlobalOnly(await path.Gather(cancellation));
        public Task<bool> Nominate(string description, CancellationToken cancellation) =>
            GlobalOnly(description) is { } filtered ? path.Nominate(filtered, cancellation) : Task.FromResult(false);

        private static string? GlobalOnly(string? sdp)
        {
            var clean = IceVideoProtocol.FilterLocalDescription(sdp, AddressFamilyPreference.IPv6Only);
            if (clean is null) return null;
            return IceVideoProtocol.FilterDescription(string.Join("\r\n", clean.Split("\r\n").Where(line =>
                !line.StartsWith("a=candidate:", StringComparison.Ordinal) ||
                line.EndsWith(" typ host", StringComparison.Ordinal) &&
                (IPAddress.Parse(line.Split(' ')[4]).GetAddressBytes()[0] & 0xe0) == 0x20)));
        }
    }

    // A changing lossless pattern. The Viewer acknowledges only decoded bytes.
    private static byte[] Pixels(int sequence)
    {
        var pixels = new byte[Width * Height * 4];
        for (int y = 0; y < Height; ++y)
            for (int x = 0; x < Width; ++x)
            {
                int i = (y * Width + x) * 4;
                pixels[i] = (byte)(x / 8 + sequence);
                pixels[i+1] = (byte)(y / 8 * 16);
                pixels[i+2] = (byte)(x / 10 == sequence - 1 ? 245 : 32);
                pixels[i+3] = 255;
            }
        return pixels;
    }

    internal static async Task Exchange(IQuicDatagrams quic, int budget, bool sender, CancellationToken ct, Action? decodedFirst = null)
    {
        var channel = new DatagramVideoChannel(budget, quic.SendAsync, quic.ReceiveAsync) { KeyFrameRepair = true };
        for (int n = 1; n <= Frames; ++n)
        {
            if (sender)
            {
                var pixels = Pixels(n);
                var frame = new MediaFrame(MediaCodec.DeflateBgra, n, 0, Width, Height, true, false, 0, 0,
                    MediaProtocol.EmptyCaptureMetadata(), DeflateBgra.Encode(pixels).Data);
                await channel.Write(frame, ct);
                var ack = await quic.ReceiveAsync(ct);
                if (!ack.Span.SequenceEqual(SHA256.HashData(pixels))) throw new IOException("Decoded pixel mismatch");
            }
            else
            {
                var frame = await channel.Read(ct);
                if (frame.Sequence != n || frame.Width != Width || frame.Height != Height || !MediaProtocol.CanStartPath(frame))
                    throw new IOException("Unexpected probe frame");
                var decoded = new byte[Width * Height * 4];
                DeflateBgra.Decode(frame, decoded);
                if (n == 1) decodedFirst?.Invoke();
                await quic.SendAsync(SHA256.HashData(decoded), ct);
            }
        }
    }
}
