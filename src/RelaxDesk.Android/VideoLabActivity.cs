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
        string? initialKey = null;
        try
        {
            string[] input = File.ReadAllLines(path);
            File.Delete(path);
            var surface = holder.Surface!;
            string report = await Task.Run(async () =>
            {
                var lab = new VideoLab(int.Parse(input[4]), int.Parse(input[5]), int.Parse(input[6]), int.Parse(input[7]),
                    int.Parse(input[8]), bool.Parse(input[9])) { Chart = bool.Parse(input[10]),
                    Blur = input.Length > 11 ? input[11] : "",
                    LegacyQueue = input.Length > 14 && bool.Parse(input[14]),
                    AutoPath = input.Length > 12 && input[12] == "auto" };
                await using var usb = input.Length > 13 && input[13].Length > 0 ? new VideoLabUsb() : null;
                if (usb is not null) await usb.Open(input[13], stop.Token);
                if (lab.Seconds is > 16 and <= 1200) stop.CancelAfter(TimeSpan.FromSeconds(lab.Seconds + 23));
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using var viewer = new SessionClient
                {
                    ClientPlatform = "Android", Network = lab.AutoPath ? NetworkMode.Auto : NetworkMode.Udp, H264Only = true,
                    OpenDeviceKey = () => ECDsa.Create(key.ExportParameters(true)),
                    RequestDirectTcp = false, ConnectQuic = (endpoint, certificate) =>
                    {
                        if (usb is null) return MobileQuicDatagrams.Connect(endpoint, certificate);
                        if (endpoint.Port != 48200) throw new InvalidDataException("Wrong USB fixture port");
                        return MobileQuicDatagrams.Connect(new(System.Net.IPAddress.Loopback, endpoint.Port), certificate);
                    },
                    VideoReceiveDiagnostic = message =>
                    {
                        if (message.StartsWith("media_fallback phase=initial_key ", StringComparison.Ordinal))
                            initialKey = lab.InitialKeyProgress = message;
                    },
                    VideoBootstrapStalled = lab.AutoPath ? lab.BootstrapStalled : null,
                    RequestKeyFrameRepair = true, RequestQuicFile = !lab.AutoPath, RequestQuicAttachments = !lab.AutoPath,
                    RequestQuicControl = !lab.AutoPath, RequestQuicRecovery = lab.AutoPath, RequestedInitialVideoSettings = lab.Settings,
                    RequestedVideoProfile = lab.BlurProfile,
                    RequestPredictionRepair = lab.Parity,
                    RequestStripedRepair = lab.Striped,
                    AdaptiveReorder = lab.Adaptive,
                    PredictionRepaired = lab.Repaired,
                    TrackAvcKeyProgress = lab.DeferKeyRetry,
                    ReorderBudget = lab.Budget, TestVideoReceive = lab.Delay == 0 && !lab.LoseRecoveryKeys ? null : lab.Impair
                };
                viewer.ConnectionStepChanged += step =>
                {
                    if (step.StartsWith("media-quic-", StringComparison.Ordinal)) lab.QuicStage = step;
                };
                await viewer.ConnectWithPassword(input[0], 48200, input[1], input[2], input[3],
                    (pin, _) => Task.FromResult(pin == input[1]), stop.Token);
                if (lab.AutoPath ? !viewer.SupportsQuicRecovery : viewer.Video.TransportName != "UDP" || !viewer.KeyFrameRepair)
                    throw new IOException("Unexpected mobile path");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                lab.InitialPath = viewer.Video.TransportName;
                var first = await viewer.Video.Read(stop.Token);
                lab.FirstReadMs = timer.ElapsedMilliseconds;
                lab.Bridge = usb is null ? null : new { usb.Uploaded, usb.Received };
                if (!lab.AutoPath)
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
            File.WriteAllText(Path.Combine(root, "report"), "FAIL " + detail + " " + initialKey + " " +
                error.GetBaseException().StackTrace?.Split('\n').FirstOrDefault());
        }
        finally { Finish(); }
    }
}
#endif
