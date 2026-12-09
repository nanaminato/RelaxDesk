using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

// One reliable, authenticated session stream per display. The session owns the
// stream admission and closes obsolete streams when its display layout changes.
public sealed class DisplayVideoChannel : IVideoFrameChannel
{
    private const string BindKind = "display-media-bind-v1";
    public const string AttachmentKind = "display-media-attach-v1";
    public const string RequestKind = "display-media-request-v1";
    public const string OfferKind = "display-media-offer-v1";
    public const string UnavailableKind = "display-media-unavailable-v1";
    private readonly DisplayWindowRegion _region;
    private readonly TcpTlsVideoChannel _video;

    private DisplayVideoChannel(Stream stream, DisplayWindowRegion region)
    {
        this._region = region;
        _video = new(stream, displayGeneration: true, videoGeneration: true);
    }

    public string DisplayId => _region.DisplayId;
    public string TransportName => _video.TransportName;

    public static bool MatchesOffer(Packet offer, Packet request, DisplayWindowRegion region) =>
        request.Sequence > 0 && request == new Packet(RequestKind, request.Sequence,
            DisplayId: region.DisplayId, DisplayGeneration: region.Generation) &&
        DeviceDirectoryProtocol.IsHash(offer.Text) &&
        offer == new Packet(OfferKind, request.Sequence, Width: region.VideoRegion.Width,
            Height: region.VideoRegion.Height, Text: offer.Text, DisplayId: region.DisplayId,
            DisplayGeneration: region.Generation);

    public static Packet AttachmentBinding(string ticket, string displayId, long generation)
    {
        if (!DeviceDirectoryProtocol.IsHash(ticket) || displayId.Length is < 1 or > 32 ||
            displayId == "all" || generation is < 1 or > 1_000_000)
            throw new InvalidDataException("Invalid display media attachment");
        return new(AttachmentKind, Text: ticket, DisplayId: displayId, DisplayGeneration: generation);
    }

    public static async Task<DisplayVideoChannel> Open(Stream stream, DisplaySessionInfo session, string displayId,
        int? maximumVideoHeight, CancellationToken cancellation)
    {
        var region = GetRegion(session, displayId, maximumVideoHeight);
        await Wire.Write(stream, Binding(region), cancellation).ConfigureAwait(false);
        return new(stream, region);
    }

    public static async Task<DisplayVideoChannel> Accept(Stream stream, DisplaySessionInfo session,
        int? maximumVideoHeight, CancellationToken cancellation)
    {
        var binding = await Wire.Read(stream, cancellation, 1024).ConfigureAwait(false);
        if (binding.Kind != BindKind || binding.DisplayId is null)
            throw new InvalidDataException("Missing display media binding");
        var region = GetRegion(session, binding.DisplayId, maximumVideoHeight);
        if (binding != Binding(region)) throw new InvalidDataException("Display media binding does not match the current layout");
        return new(stream, region);
    }

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        var frame = await _video.Read(cancellation).ConfigureAwait(false);
        ValidateFrame(frame);
        return frame;
    }

    public Task Write(MediaFrame frame, CancellationToken cancellation)
    {
        ValidateFrame(frame);
        return _video.Write(frame, cancellation);
    }

    private void ValidateFrame(MediaFrame frame)
    {
        if (frame.DisplayGeneration != _region.Generation || frame.VideoGeneration <= 0 ||
            frame.Width != _region.VideoRegion.Width || frame.Height != _region.VideoRegion.Height)
            throw new InvalidDataException("Video frame does not match its bound display layout");
    }

    private static DisplayWindowRegion GetRegion(DisplaySessionInfo session, string displayId, int? maximumVideoHeight) =>
        DisplayWindowLayout.CalculateIndependent(session, maximumVideoHeight).SingleOrDefault(region => region.DisplayId == displayId)
        ?? throw new InvalidDataException("Display media binding is outside the current grant");

    private static Packet Binding(DisplayWindowRegion region) => new(BindKind, Width: region.VideoRegion.Width,
        Height: region.VideoRegion.Height, DisplayId: region.DisplayId, DisplayGeneration: region.Generation);
}
