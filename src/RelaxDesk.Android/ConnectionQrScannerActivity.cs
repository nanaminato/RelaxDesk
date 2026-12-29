using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Connection;
using ZXing;
using Camera = Android.Hardware.Camera;
using Orientation = Android.Widget.Orientation;
using Result = Android.App.Result;

namespace RelaxDesk.Mobile;

// The compatibility camera API provides NV21 preview frames on supported Android versions.
#pragma warning disable CS0618
[Activity(Exported = false, ScreenOrientation = ScreenOrientation.Portrait,
    Theme = "@style/Theme.RelaxDesk")]
public sealed class ConnectionQrScannerActivity : Activity, ISurfaceHolderCallback, Camera.IPreviewCallback
{
    internal const string ResultText = "relaxdesk_connection_qr";
    const string CameraPermission = global::Android.Manifest.Permission.Camera;
    const int CameraPermissionRequest = 1;

    readonly BarcodeReaderGeneric reader = new()
    {
        AutoRotate = true,
        Options = new() { PossibleFormats = [BarcodeFormat.QR_CODE] }
    };
    SurfaceView preview = null!;
    TextView hint = null!;
    Camera? camera;
    bool resumed, surfaceReady, decoding;
    int previewWidth, previewHeight;
    long nextFrame;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        var palette = AndroidTheme.GetPalette(this);
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(global::Android.Graphics.Color.Black);
        page.SetOnApplyWindowInsetsListener(new MainActivity.InsetsListener((top, bottom, left, right) =>
            page.SetPadding(left, top, right, bottom)));

        hint = FluentUi.Text(this, AndroidStrings.Get("qr_scan_hint"), 15f, global::Android.Graphics.Color.White);
        hint.Gravity = GravityFlags.Center;
        int inset = FluentUi.Dp(this, 16);
        hint.SetPadding(inset, inset, inset, inset);
        page.AddView(hint, new LinearLayout.LayoutParams(-1, -2));

        var previewHost = new FrameLayout(this);
        preview = new SurfaceView(this);
        preview.Holder!.AddCallback(this);
        previewHost.AddView(preview, new FrameLayout.LayoutParams(-1, -1));

        int frameSize = FluentUi.Dp(this, 240);
        var reticle = new View(this);
        reticle.Background = AndroidTheme.MakeRounded(
            global::Android.Graphics.Color.Transparent, FluentUi.Dp(this, 16),
            global::Android.Graphics.Color.ParseColor("#CCFFFFFF"), FluentUi.Dp(this, 2));
        previewHost.AddView(reticle, new FrameLayout.LayoutParams(frameSize, frameSize)
        {
            Gravity = GravityFlags.Center
        });
        page.AddView(previewHost, new LinearLayout.LayoutParams(-1, 0, 1));

        var footer = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        footer.SetGravity(GravityFlags.Center);
        footer.SetPadding(inset, FluentUi.Dp(this, 12), inset, FluentUi.Dp(this, 16));
        var cancel = FluentUi.Button(this, palette, AndroidStrings.Get("cancel"), heightDp: 48);
        cancel.Click += (_, _) => Finish();
        footer.AddView(cancel, new LinearLayout.LayoutParams(FluentUi.Dp(this, 180), FluentUi.Dp(this, 48)));
        page.AddView(footer, new LinearLayout.LayoutParams(-1, -2));

        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this, immersiveDark: true);
        page.RequestApplyInsets();
        if (CheckSelfPermission(CameraPermission) != Permission.Granted && savedInstanceState is null)
            RequestPermissions([CameraPermission], CameraPermissionRequest);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != CameraPermissionRequest) return;
        if (grantResults is not [Permission.Granted])
            FailCamera();
        else
            StartPreview();
    }

    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        StartPreview();
    }

    protected override void OnPause()
    {
        resumed = false;
        StopPreview();
        base.OnPause();
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        surfaceReady = true;
        StartPreview();
    }

    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height) { }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        surfaceReady = false;
        StopPreview();
    }

    void StartPreview()
    {
        if (!resumed || !surfaceReady || IsFinishing || camera is not null ||
            CheckSelfPermission(CameraPermission) != Permission.Granted) return;
        try
        {
            using var info = new Camera.CameraInfo();
            int cameraId = 0;
            for (; cameraId < Camera.NumberOfCameras; cameraId++)
            {
                Camera.GetCameraInfo(cameraId, info);
                if (info.Facing == CameraFacing.Back) break;
            }
            if (cameraId == Camera.NumberOfCameras) { FailCamera(); return; }
            camera = Camera.Open(cameraId);
            if (camera is null) { FailCamera(); return; }
            using var settings = camera.GetParameters()!;
            settings.PreviewFormat = global::Android.Graphics.ImageFormatType.Nv21;
            if (settings.SupportedFocusModes?.Contains(Camera.Parameters.FocusModeContinuousPicture) == true)
                settings.FocusMode = Camera.Parameters.FocusModeContinuousPicture;
            camera.SetParameters(settings);
            using var size = settings.PreviewSize!;
            previewWidth = size.Width;
            previewHeight = size.Height;
            int rotation = (int)(WindowManager?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0) * 90;
            camera.SetDisplayOrientation((info.Orientation - rotation + 360) % 360);
            camera.SetPreviewDisplay(preview.Holder);
            camera.SetPreviewCallback(this);
            camera.StartPreview();
        }
        catch (Exception error) when (error is Java.Lang.RuntimeException or Java.IO.IOException)
        {
            StopPreview();
            FailCamera();
        }
    }

    void StopPreview()
    {
        var active = camera;
        camera = null;
        if (active is null) return;
        try
        {
            active.SetPreviewCallback(null);
            active.StopPreview();
        }
        catch (Java.Lang.RuntimeException) { }
        finally
        {
            active.Release();
            active.Dispose();
        }
    }

    public async void OnPreviewFrame(byte[]? data, Camera? source)
    {
        long now = SystemClock.ElapsedRealtime();
        if (data is null || !resumed || source != camera || decoding || now < nextFrame) return;
        int width = previewWidth, height = previewHeight;
        if (width <= 0 || height <= 0 || (long)width * height > data.Length) return;

        nextFrame = now + 200;
        decoding = true;
        try
        {
            var decoded = await Task.Run(() => reader.Decode(
                new PlanarYUVLuminanceSource(data, width, height, 0, 0, width, height, false)));
            if (!resumed || IsFinishing || source != camera || decoded is null) return;
            if (ConnectionQr.Parse(decoded.Text) is null)
            {
                hint.Text = AndroidStrings.Get("qr_invalid");
                return;
            }
            using var result = new Intent();
            result.PutExtra(ResultText, decoded.Text);
            SetResult(Result.Ok, result);
            Finish();
        }
        finally { decoding = false; }
    }
    void FailCamera()
    {
        Toast.MakeText(this, AndroidStrings.Get("qr_camera_unavailable"), ToastLength.Long)?.Show();
        Finish();
    }
}
#pragma warning restore CS0618
