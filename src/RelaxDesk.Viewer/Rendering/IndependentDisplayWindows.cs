using System.IO;
using System.Security.Authentication;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    SessionClient? independentDisplayClient;

    async Task ReceiveIndependentDisplay(SessionClient connection, Packet offer, CancellationToken sessionToken)
    {
        var window = displayWindows.FirstOrDefault(view =>
            view.IndependentRequest is { } request && request.Sequence == offer.Sequence);
        if (window?.IndependentRequest is not { } pending || !ReferenceEquals(independentDisplayClient, connection))
            return;
        window.IndependentRequest = null;
        window.IndependentUnavailable = offer == new Packet(DisplayVideoChannel.UnavailableKind, pending.Sequence,
            DisplayId: pending.DisplayId, DisplayGeneration: pending.DisplayGeneration);
        if (offer.Kind != DisplayVideoChannel.OfferKind ||
            displaySession is not { Ready: true } display || display.Generation != pending.DisplayGeneration)
            return;
        var layout = display.Snapshot;
        int? maximumHeight = videoSettingsSession?.Current.MaximumHeight;
        var region = DisplayWindowLayout.CalculateIndependent(layout, maximumHeight)
            .FirstOrDefault(item => item.DisplayId == pending.DisplayId);
        if (region is null) return;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        window.IndependentStop = stop;
        try
        {
            using var scope = new DisplayVideoSession(layout, maximumHeight);
            using var attachment = await connection.AttachDisplayVideo(pending, offer, region, scope, stop.Token);
            await Task.Run(() =>
            {
                using var decoder = new H264Decoder(region.VideoRegion.Width, region.VideoRegion.Height, hardware: false);
                while (true)
                {
                    var frame = attachment.Channel.Read(stop.Token).GetAwaiter().GetResult();
                    var pixels = decoder.Decode(frame.Data, frame.Timestamp100ns);
                    if (pixels is null) continue;
                    var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32,
                        null, pixels, frame.Width * 4);
                    bitmap.Freeze();
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (!displayWindows.Contains(window) || displaySession?.Generation != region.Generation) return;
                        window.IndependentFrame = true;
                        window.Brush.ImageSource = bitmap;
                        window.Brush.Viewbox = new(0, 0, bitmap.PixelWidth, bitmap.PixelHeight);
                    }, System.Windows.Threading.DispatcherPriority.Render, stop.Token).Task.GetAwaiter().GetResult();
                }
            }, stop.Token);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or AuthenticationException or
            OperationCanceledException or ObjectDisposedException or System.Runtime.InteropServices.ExternalException)
        {
            if (!stop.IsCancellationRequested) ViewerSessionLog.Record("independent-display-ended", error);
        }
        finally
        {
            if (window.IndependentOnly && window.IndependentFrame && displayWindows.Contains(window))
                ReleaseDisplayWindowInputs(window);
            window.IndependentStop = null;
            window.IndependentFrame = false;
            if (!window.IndependentOnly && displayWindows.Contains(window) && displayWindowFrame?.Bitmap is { } fallback)
                SetDisplayWindowBrush(window, fallback);
        }
    }
}
