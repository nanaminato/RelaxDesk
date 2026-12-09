using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Display;

internal static class DisplayVideoChannelChecks
{
    public static async Task<int> Run()
    {
        var left = new DisplayInfo("left", new(-3840, 0, 3840, 2160), 0, 96, 96, false, false);
        var main = new DisplayInfo("main", new(0, 0, 3840, 2160), 0, 96, 96, true, false);
        var session = new DisplaySessionInfo([left, main], ["left", "main"], "main", 7);
        var frame = new MediaFrame(MediaCodec.H264, 1, 0, 3840, 2160, true, true,
            0, 0, [], [1], DisplayGeneration: 7, VideoGeneration: 1);
        var region = DisplayWindowLayout.CalculateIndependent(session).Single(item => item.DisplayId == "left");
        var request = new Packet(DisplayVideoChannel.RequestKind, 9, DisplayId: "left", DisplayGeneration: 7);
        var offer = new Packet(DisplayVideoChannel.OfferKind, 9, Width: 3840, Height: 2160, Text: new string('A', 64),
            DisplayId: "left", DisplayGeneration: 7);
        if (!DisplayVideoChannel.MatchesOffer(offer, request, region) ||
            DisplayVideoChannel.MatchesOffer(offer with { Sequence = 8 }, request, region) ||
            DisplayVideoChannel.MatchesOffer(offer with { DisplayId = "main" }, request, region) ||
            DisplayVideoChannel.MatchesOffer(offer with { Width = 1920 }, request, region) ||
            DisplayVideoChannel.MatchesOffer(offer with { Text = "invalid" }, request, region) ||
            DisplayVideoChannel.MatchesOffer(offer with { DisplayGeneration = 6 }, request, region))
            throw new IOException("Display media offer validation did not enforce the pending request");
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        var leftWriter = await DisplayVideoChannel.Open(first, session, "left", null, default);
        var mainWriter = await DisplayVideoChannel.Open(second, session, "main", null, default);
        await leftWriter.Write(frame, default);
        await mainWriter.Write(frame with { Data = [2] }, default);
        first.Position = second.Position = 0;
        var leftReader = await DisplayVideoChannel.Accept(first, session, null, default);
        var mainReader = await DisplayVideoChannel.Accept(second, session, null, default);
        if (leftReader.DisplayId != "left" || mainReader.DisplayId != "main" ||
            (await leftReader.Read(default)).Data is not [1] || (await mainReader.Read(default)).Data is not [2])
            throw new IOException("Independent streams mixed frames with identical sequence values");

        first.Position = 0;
        await Reject(() => DisplayVideoChannel.Accept(first, session with { Generation = 8 }, null, default));
        first.Position = 0;
        await Reject(() => DisplayVideoChannel.Accept(first, session with { Allowed = ["main"] }, null, default));
        first.Position = 0;
        await Reject(() => DisplayVideoChannel.Accept(first, session, 1080, default));
        await Reject(() => leftWriter.Write(frame with { DisplayGeneration = 8 }, default));
        await Reject(() => leftWriter.Write(frame with { Width = 1920 }, default));

        using var staleFrame = new MemoryStream();
        await DisplayVideoChannel.Open(staleFrame, session, "left", null, default);
        await MediaProtocol.Write(staleFrame, frame with { DisplayGeneration = 6 });
        staleFrame.Position = 0;
        var bound = await DisplayVideoChannel.Accept(staleFrame, session, null, default);
        await Reject(() => bound.Read(default));

        using var scope = new DisplayVideoSession(session);
        using var active = new MemoryStream();
        using var activeMedia = await scope.Open(active, "left", default);
        using var duplicate = new MemoryStream();
        await Reject(() => scope.Open(duplicate, "left", default));
        if (duplicate.Length != 0)
            throw new IOException("Duplicate local attachment sent a binding before rejecting it");
        await DisplayVideoChannel.Open(duplicate, session, "left", null, default);
        duplicate.Position = 0;
        await Reject(() => scope.Accept(duplicate, default));
        if (duplicate.CanRead || !active.CanRead)
            throw new IOException("Duplicate attach closed the active stream or leaked the rejected stream");

        activeMedia.Dispose();
        using var replacement = new MemoryStream();
        using var replacementMedia = await scope.Open(replacement, "left", default);
        using var other = new MemoryStream();
        using var otherMedia = await scope.Open(other, "main", default);
        activeMedia.Dispose();
        if (active.CanRead || !replacement.CanRead || !other.CanRead)
            throw new IOException("Display stream close affected the replacement or a different display");
        scope.Dispose();
        if (replacement.CanRead || other.CanRead)
            throw new IOException("Closing the display scope left a stream open");

        using var next = new DisplayVideoSession(session with { Generation = 8 });
        first.Position = 0;
        await Reject(() => next.Accept(first, default));
        Console.WriteLine("PASS 18 independent display channel contracts: offer validation, stream identity, generation, grant, dimensions, duplicates, and stream cleanup");
        return 18;
    }

    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid independent display stream was accepted");
    }
}