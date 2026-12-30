using RelaxDesk.Core.Media;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    // The fixture stops on update 181, without requesting a key. Fail explicitly if the
    // device does not emit a key there. Dequeuing here simulates a fast sender only.
    internal static async Task CheckStaticBlur(bool hardware)
    {
        foreach (string group in new[] { "A", "B" })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var queue = new LatestQueue<QueuedFrame>();
            int force = 0;
            long written = 0;
            var options = new ProducerOptions(queue, hardware ? "test-hardware" : "test-software", ["h264"],
                RequestedKeyFrame: () => Interlocked.Exchange(ref force, 0) != 0,
                ReliableVideo: () => false, WaitForViewer: () => false,
                Failed: (_, _, error) => queue.Complete(error), Cancellation: stop.Token,
                DisplaySelection: null, Displays: null, DisplayChanged: (_, _) => { }, ReleaseInput: () => { },
                Video: new HostVideoSettings(initialRequest: new(60, 20_000_000, 1)),
                RateControl: VideoRateControlPreference.ConstantBitrate,
                LastWritten: () => Interlocked.Read(ref written), StaticProbeGroup: group);
            var producer = Task.Factory.StartNew(() => Produce(options), stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                async Task<QueuedFrame> Receive()
                {
                    var item = await queue.Read(stop.Token);
                    if (item.Frame.Sequence != written + 1 || item.Frame.HardwareEncoded != hardware)
                        throw new IOException("Unexpected encoder fallback or frame loss");
                    Interlocked.Exchange(ref written, item.Frame.Sequence);
                    return item;
                }

                for (int i = 1; i < 181; ++i) await Receive();
                var key = await Receive();
                if (!key.Frame.KeyFrame) throw new IOException("No natural key at the stop point");
                int bytes = 0;
                if (group == "B")
                {
                    var extra = await Receive();
                    if (extra.RefinementKey != 181) throw new IOException("Missing matched refinement");
                    bytes = extra.Frame.Data.Length;
                }
                await Task.Delay(350, stop.Token);
                if (queue.Depth != 0) throw new IOException("Unexpected repeated static frame");
                Interlocked.Exchange(ref force, 1);
                var recovery = await Receive();
                if (!recovery.Frame.KeyFrame || recovery.RefinementKey != 0) throw new IOException("Expected recovery key");
                await Task.Delay(350, stop.Token);
                if (queue.Depth != 0) throw new IOException("Recovery renewed static budget");
                Console.WriteLine($"PASS static group={group} key=181 extra_bytes={bytes} recovery={written} idle=true");
            }
            finally
            {
                stop.Cancel();
                try { await producer; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }
}
