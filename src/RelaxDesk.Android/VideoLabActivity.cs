#if VIDEO_LAB
using Android.App;
using Android.OS;
using Android.Views;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

// Debug QA app only. No credentials in intents, logs or shared storage.
[Activity(Name = "com.relaxdesk.viewer.videolab.Run", Exported = true,
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar")]
public sealed class VideoLabActivity : Activity, ISurfaceHolderCallback
{
    readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(24));
    bool running;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        var output = new SurfaceView(this) { KeepScreenOn = true };
        output.Holder!.AddCallback(this);
        SetContentView(output);
    }

    public void SurfaceDestroyed(ISurfaceHolder holder) => stop.Cancel();
    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height) { }

    public async void SurfaceCreated(ISurfaceHolder holder)
    {
        if (running) return;
        running = true;
        string root = FilesDir!.AbsolutePath;
        string path = Path.Combine(root, "request");
        if (!File.Exists(path)) { Finish(); return; }
        try
        {
            string[] input = File.ReadAllLines(path);
            File.Delete(path);
            var surface = holder.Surface!;
            string report = await Task.Run(async () =>
            {
                var lab = new VideoLab(int.Parse(input[4]), int.Parse(input[5]), int.Parse(input[6]), int.Parse(input[7]),
                    int.Parse(input[8]), bool.Parse(input[9])) { Chart = bool.Parse(input[10]),
                    Blur = input.Length > 11 ? input[11] : "" };
                if (lab.Seconds is > 16 and <= 1200) stop.CancelAfter(TimeSpan.FromSeconds(lab.Seconds + 23));
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using var viewer = new SessionClient
                {
                    ClientPlatform = "Android", Network = NetworkMode.Udp, H264Only = true,
                    OpenDeviceKey = () => ECDsa.Create(key.ExportParameters(true)),
                    RequestDirectTcp = false, ConnectQuic = MobileQuicDatagrams.Connect,
                    RequestKeyFrameRepair = true, RequestQuicFile = true, RequestQuicAttachments = true,
                    RequestQuicControl = true, RequestedInitialVideoSettings = lab.Settings,
                    RequestedVideoProfile = lab.BlurProfile,
                    RequestPredictionRepair = lab.Parity,
                    RequestStripedRepair = lab.Striped,
                    AdaptiveReorder = lab.Adaptive,
                    PredictionRepaired = lab.Repaired,
                    ReorderBudget = lab.Budget, TestVideoReceive = lab.Delay == 0 ? null : lab.Impair
                };
                await viewer.ConnectWithPassword(input[0], 48200, input[1], input[2], input[3],
                    (pin, _) => Task.FromResult(pin == input[1]), stop.Token);
                if (viewer.Video.TransportName != "UDP" || !viewer.KeyFrameRepair)
                    throw new IOException("Unexpected mobile path");
                var first = await viewer.Video.Read(stop.Token);
                await viewer.WriteControl(new Packet("display-ready-v2", 1, DisplayGeneration: first.DisplayGeneration), stop.Token);
                return lab.Measure(viewer, first, stop.Token, surface);
            });
            var temp = Path.Combine(root, "partial");
            File.WriteAllText(temp, "VIDEO " + report);
            File.Move(temp, Path.Combine(root, "report"), true);
        }
        catch (Exception error)
        {
            string detail = error.GetBaseException() is IOException io && io.TargetSite?.DeclaringType == typeof(VideoLab)
                ? io.Message : error.GetBaseException().GetType().Name;
            File.WriteAllText(Path.Combine(root, "report"), "FAIL " + detail + " " +
                error.GetBaseException().StackTrace?.Split('\n').FirstOrDefault());
        }
        finally { Finish(); }
    }
}
#endif
