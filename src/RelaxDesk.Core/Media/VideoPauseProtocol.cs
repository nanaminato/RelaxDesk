using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Media;

public static class VideoPauseProtocol
{
    public const string Capability = "video-pause-v1";
    public const string Request = "video-pause-request-v1";
    public const string Acknowledgement = "video-pause-ack-v1";

    public static Packet Change(long revision, bool paused, string? displayId = null, long displayGeneration = 0) =>
        new(Request, revision, Up: paused, DisplayId: displayId, DisplayGeneration: displayGeneration);
    public static Packet Response(Packet request) => request with { Kind = Acknowledgement };

    public static bool ValidRequest(Packet packet) =>
        packet.Sequence > 0 && (packet.DisplayId is null ? packet.DisplayGeneration == 0 :
            packet.DisplayId.Length is >= 1 and <= 32 && !packet.DisplayId.Any(c => c < 32) && packet.DisplayGeneration > 0) &&
        packet == Change(packet.Sequence, packet.Up, packet.DisplayId, packet.DisplayGeneration);

    public static bool ValidResponse(Packet packet) =>
        packet.Kind == Acknowledgement && ValidRequest(packet with { Kind = Request });
}
