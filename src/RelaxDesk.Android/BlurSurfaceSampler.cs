#if VIDEO_LAB
using System.Diagnostics;
using Android.Graphics;
using Android.Views;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Mobile;

// Separate QA-only observer. At most one PixelCopy outstanding, never wait
// inside the receive/decode loop. Only synthetic chart samples go into reports.
internal sealed class BlurSurfaceSampler
{
    private sealed class Callback : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        public TaskCompletionSource<int> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnPixelCopyFinished(int result) => Done.TrySetResult(result);
    }

    public readonly List<int[]> Samples = [];
    public int Failures { get; private set; }

    public async Task Sample(Surface surface, Stopwatch clock, int warmup, CancellationToken cancellation)
    {
        const int width = PeriodicBlurChart.CropWidth, height = PeriodicBlurChart.CropHeight;
        var chart = new PeriodicBlurChart(true);
        var pixels = new int[width * height];
        using var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
        using var rect = new Rect(0, 0, width, height);
        using var handler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
        using var callback = new Callback();
        int last = 0;
        while (!cancellation.IsCancellationRequested && Samples.Count < 15000)
        {
            await Task.Delay(9);
            if (cancellation.IsCancellationRequested || clock.ElapsedMilliseconds < warmup * 1000 - 500) continue;
            callback.Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PixelCopy.Request(surface, rect, bitmap, callback, handler);
            int result = await callback.Done.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (result != 0) { ++Failures; continue; }
            int ms = (int)clock.ElapsedMilliseconds - warmup * 1000;
            bitmap.GetPixels(pixels, 0, width, 0, 0, width, height);
            int step = chart.Measure(pixels, out int fixedLoss, out int movingLoss, out int fixedError, out int movingError);
            if (step <= 0) { ++Failures; continue; }
            if (step == last && Samples.Count > 0 && ms - Samples[^1][0] < 40) continue;
            Samples.Add([ms, step, fixedLoss, movingLoss, fixedError, movingError]);
            last = step;
        }
    }
}
#endif
