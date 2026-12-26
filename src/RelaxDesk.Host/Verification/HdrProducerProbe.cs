using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    // Explicit local acceptance. No listener, input session, clipboard or frame files.
    internal static async Task CheckHdrProducer()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queue = new LatestQueue<QueuedFrame>();
        int disabled = 0, force = 1;
        var options = new ProducerOptions(queue, "dxgi", ["h264", MediaProtocol.Hevc],
            RequestedKeyFrame: () => Interlocked.Exchange(ref force, 0) != 0,
            ReliableVideo: () => true, WaitForViewer: () => false,
            Failed: (_, _, error) => queue.Complete(error), Cancellation: stop.Token,
            DisplaySelection: new WindowsDisplaySelection(null), Displays: null,
            DisplayChanged: (_, _) => { }, ReleaseInput: () => { },
            AllowHdr: () => Volatile.Read(ref disabled) == 0);
        var producer = Task.Factory.StartNew(() => Produce(options), stop.Token,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var first = (await queue.Read(stop.Token)).Frame;
            if (!first.HevcHdr || !first.KeyFrame || !HevcHdrFormat.IsMain10Pq(first.Data))
                throw new IOException("Requires an HDR display and Main10 encoder");
            using var decoder = new MediaDecoder(() => Interlocked.Exchange(ref force, 1), Console.WriteLine);
            using var hdr = decoder.DecodeSurface(first) ?? throw new IOException("Missing HDR surface");
            int generation = decoder.Generation;
            Interlocked.Exchange(ref disabled, 1);
            // Exercise the race where the previous iteration already consumed the refresh.
            MediaFrame fallback;
            do { fallback = queue.Read(stop.Token).AsTask().GetAwaiter().GetResult().Frame; } while (fallback.HevcHdr);
            if (fallback.Codec != MediaCodec.Hevc || !fallback.KeyFrame || HevcHdrFormat.IsMain10Pq(fallback.Data))
                throw new IOException("Expected ordinary HEVC keyframe");
            using var sdr = decoder.DecodeSurface(fallback) ?? throw new IOException("Missing SDR surface");
            if (decoder.Generation == generation) throw new IOException("Decoder was not rebuilt");
            Console.WriteLine($"PASS production capture {first.Width}x{first.Height} and same-session HDR -> SDR HEVC keyframe, P010 -> NV12");
        }
        finally
        {
            stop.Cancel();
            try { await producer; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
