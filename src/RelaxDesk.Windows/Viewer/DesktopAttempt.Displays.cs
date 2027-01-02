using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

internal enum DisplayDecodePath { Gpu, HardwareBitmap, SoftwareBitmap }

internal sealed partial class DesktopAttempt
{
    internal Action<string, DisplayDecodePath>? BeforeDisplayDecodeForVerification { get; init; }
    private readonly Dictionary<long, TaskCompletionSource<Packet>> _displayOffers = [];

    internal bool IsIndependentLayout(DisplaySessionInfo state) =>
        client.DirectControlEndpoint is not null && !state.Unavailable && state.Allowed.Length >= 2 &&
        !state.Allowed.Contains("all") && !DisplayTopology.FitsFrame(DisplayTopology.Union(state.Displays));

    internal async Task RenderDisplay(DisplaySessionInfo state, DisplayWindowRegion region, nint hwnd,
        DisplayDecodePath path, Func<bool> attached, SemaphoreSlim redraw, Action<Func<RemoteInput, bool>> presented, CancellationToken close)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token, close);
        var token = stop.Token;
        var response = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        Packet request;
        int generation;
        int? maximumHeight;
        lock (_order)
        {
            if (_settings is not { Ready: true } settings || _display is not { Ready: true } display ||
                state.Generation != display.Generation || !IsIndependentLayout(state) ||
                !Regions(state).Contains(region) || _displayOffers.Count >= 2)
                throw new IOException("Independent display is no longer available");
            generation = settings.Current.Generation;
            maximumHeight = settings.Current.MaximumHeight;
            request = new(DisplayVideoChannel.RequestKind, ++_sequence, DisplayId: region.DisplayId,
                DisplayGeneration: state.Generation);
            if (!TryQueue(request)) throw new IOException("Display request queue unavailable");
            _displayOffers.Add(request.Sequence, response);
        }
        Packet offer;
        try { offer = await response.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
        finally { lock (_order) _displayOffers.Remove(request.Sequence); }
        if (offer.Kind != DisplayVideoChannel.OfferKind) throw new IOException("Host declined independent display");
        using var scope = new DisplayVideoSession(state, maximumHeight);
        using var attachment = await client.AttachDisplayVideo(request, offer, region, scope, token).ConfigureAwait(false);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        await Task.Run(() =>
        {
            using var decoder = new H264Decoder(region.VideoRegion.Width, region.VideoRegion.Height, hardware: path != DisplayDecodePath.SoftwareBitmap);
            byte[]? pixels = path == DisplayDecodePath.Gpu ? null :
                new byte[checked(region.VideoRegion.Width * region.VideoRegion.Height * 4)];
            MediaFrame? bitmap = null;
            D3D11Renderer? renderer = null;
            GpuVideoFrame? retained = null;
            var read = attachment.Channel.Read(token);
            var paint = redraw.WaitAsync(token);
            bool ready = false;
            try
            {
                while (attached())
                {
                    var completed = Task.WhenAny(read, paint).GetAwaiter().GetResult();
                    token.ThrowIfCancellationRequested();
                    if (!attached() || _display?.Generation != state.Generation || _settings?.Current.Generation != generation) break;
                    if (completed == read)
                    {
                        var frame = read.GetAwaiter().GetResult();
                        if (frame.VideoGeneration != generation || frame.Codec != MediaCodec.H264)
                            throw new InvalidDataException("Unexpected independent video format");
                        BeforeDisplayDecodeForVerification?.Invoke(region.DisplayId, path);
                        bool produced;
                        if (pixels is null)
                        {
                            var decoded = decoder.DecodeGpu(frame.Data, frame.Timestamp100Ns);
                            produced = decoded is not null;
                            if (decoded is not null)
                            {
                                retained?.Dispose();
                                retained = decoded;
                            }
                        }
                        else
                        {
                            produced = decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels);
                            if (produced) bitmap = frame;
                        }
                        read = attachment.Channel.Read(token);
                        if (!produced) continue;
                    }
                    else paint = redraw.WaitAsync(token);
                    if (pixels is not null)
                    {
                        if (bitmap is null || !BitmapOutput.Present(hwnd, bitmap, pixels, new())) continue;
                    }
                    else
                    {
                        if (retained is null) continue;
                        if (renderer is null)
                        {
                            renderer = new(retained, hwnd);
                            renderer.SetOptions(VerticalSync, ScalingFilter);
                        }
                        if (!renderer.Present(retained, [], showPointer: false)) continue;
                    }
                    if (ready) continue;
                    stop.CancelAfter(Timeout.InfiniteTimeSpan);
                    ready = true;
                    post(() => presented(input =>
                    {
                        lock (_order)
                        {
                            if (token.IsCancellationRequested || !attached() || !InputReady ||
                                _display?.Generation != state.Generation || _settings?.Current.Generation != generation ||
                                input.Kind is "release" or "sas") return false;
                            return QueueInput(input, false, region.DisplayId);
                        }
                    }));
                }
            }
            finally
            {
                stop.Cancel();
                renderer?.Dispose();
                retained?.Dispose();
            }
        }, token).ConfigureAwait(false);
    }
}
