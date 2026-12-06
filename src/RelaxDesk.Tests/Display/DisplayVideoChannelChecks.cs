using RelaxDesk.Core;

internal static class DisplayVideoChannelChecks
{
    public static async Task<int> Run()
    {
        var left = new DisplayInfo("left", new(-3840, 0, 3840, 2160), 0, 96, 96, false, false);
        var main = new DisplayInfo("main", new(0, 0, 3840, 2160), 0, 96, 96, true, false);
        var session = new DisplaySessionInfo([left, main], ["left", "main"], "main", 7);
        var frame = new MediaFrame(MediaCodec.H264, 1, 0, 3840, 2160, true, true,
            0, 0, [], [1], DisplayGeneration: 7, VideoGeneration: 1);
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
        Console.WriteLine("PASS 7 independent display channel contracts: stream identity, generation, grant, and dimensions");
        return 7;
    }

    static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid independent display stream was accepted");
    }
}
