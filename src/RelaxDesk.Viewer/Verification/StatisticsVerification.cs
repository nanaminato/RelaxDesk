using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed class StatisticsClipboard : IContentClipboard
    {
        private readonly object _sync = new();
        private long _version = 1;
        private ClipboardContent _content = new(Text: "statistics baseline");
        public int Reads;
        public bool TryRead(ClipboardFormats formats, out ClipboardContentSnapshot snapshot)
        { lock(_sync) { Interlocked.Increment(ref Reads); snapshot = new(_version, _content.Own()); return true; } }
        public bool TryWrite(ClipboardContent value, long expected, out long written)
        { lock(_sync) { written = _version; if(expected != _version)return false; _content = value.Own(); written = ++_version; return true; } }
        public void CopyText()
        { lock(_sync) { _content = new(Text: "statistics local change"); _version++; } }
        public void Dispose() { }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint window);
    public static void VerifyStatistics(Application app,string hostApplication,string fixtures,bool udp=false,bool oversized=false,bool hostWithoutUdp=false,bool viewerWithoutUdp=false)
    {
        // This verification asserts Chinese UI labels regardless of the Windows locale.
        LocalizationManager.Current.SetLanguage("zh-CN", persist: false);
        if (SessionStatisticsWindow.FallbackDescription(null) != "" ||
            SessionStatisticsWindow.FallbackDescription("udp-attach-failed") == SessionStatisticsWindow.FallbackDescription("future-reason"))
            throw new IOException("Unknown fallback cause was presented as a UDP attachment failure");
        if (SessionPaths.FromTransport(true, "UDP", true, false, false) != new SessionPaths(SessionPath.PeerQuic, SessionPath.Relay) ||
            SessionPaths.FromTransport(true, "TCP/TLS", false, false, true) != new SessionPaths(SessionPath.Relay, SessionPath.PeerQuic) ||
            SessionPaths.FromTransport(true, "TCP/TLS", false, true, false) != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay) ||
            SessionPaths.FromTransport(true, "TCP/TLS", false, false, false) != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
            throw new IOException("Video and control routes were not classified independently");
        string root=Path.Combine(Path.GetFullPath(fixtures),"statistics-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int number=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
        string path=Path.GetFullPath(hostApplication);var info=new ProcessStartInfo(path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?path:"dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        if(!path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))info.ArgumentList.Add(path);foreach(string value in new[]{"127.0.0.1",number.ToString(),oversized ? "test-oversized-udp" : hostWithoutUdp ? "test-udp-unavailable" : "test-hardware"})info.ArgumentList.Add(value);
        using var host=Process.Start(info)??throw new IOException("Statistics Host launch failed");using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        string Read()=>host.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult()??throw new IOException("Host closed");string pin=Read().Split(": ")[1],token=Read().Split(": ")[1];_=Read();
        int approvalRequests = 0;
        var logs=Task.Run(async()=>
        {
            string? line;while((line=await host.StandardOutput.ReadLineAsync(timeout.Token)) is not null)if(line.Contains("Type APPROVE",StringComparison.Ordinal)){Interlocked.Increment(ref approvalRequests);await host.StandardInput.WriteLineAsync("APPROVE");await host.StandardInput.FlushAsync();break;}
            return await host.StandardOutput.ReadToEndAsync(timeout.Token);
        });
        var window=new ViewerWindow{ShowActivated=false};window.host.Text="127.0.0.1";window.port.Text=number.ToString();window.fingerprint.Text=pin;window.token.Password=token;window.pinnedConnection.IsChecked=true;window.gpuRendering.IsChecked=false;Task? running=null;
        var clipboard = new StatisticsClipboard();
        window._fileClipboardVerificationFactory = (_, _) => clipboard;
        window.networkMode.SelectedIndex = oversized || hostWithoutUdp || viewerWithoutUdp ? 0 : udp ? 2 : 1;
        async Task Until(Func<bool> condition){while(!condition())await Task.Delay(20,timeout.Token);}
        window.Loaded+=async(_,_)=>
        {
            try
            {
                if (viewerWithoutUdp)
                {
                    window.networkMode.SelectedIndex = 2;
                    await window.ConnectVideo().WaitAsync(timeout.Token);
                    if (!window.status.Text.Contains("本机无法使用 UDP 媒体") || window._smokeFrames != 0 ||
                        Volatile.Read(ref approvalRequests) != 0)
                        throw new IOException("Forced UDP did not reject unavailable local media before Host approval");
                    window.networkMode.SelectedIndex = 0;
                    Console.WriteLine("PASS WPF forced UDP failed locally without requesting Host approval");
                }
                running = window.ConnectVideo();
                await Until(() => window._smokeFrames > 0 || running.IsCompleted);
                if (window._smokeFrames == 0)
                {
                    await running;
                    throw new IOException($"Viewer stopped before its first frame in {window._lastPipelineFailure?.Stage ?? "connection setup"}",
                        window._lastPipelineFailure?.Error);
                }
                await Until(()=>Volatile.Read(ref clipboard.Reads)>0);clipboard.CopyText();
                if(window._sessionToolbar?.StatisticsAction.IsEnabled!=true||window._statisticsWindow is not null)throw new IOException("Statistics auto-opened or missing action");
                var actual=window._statisticsSource??throw new IOException("Source missing");int snapshots=0;int switchPath=0;
                window._statisticsSource=()=>
                {
                    Interlocked.Increment(ref snapshots);
                    var sample=actual() with { KeyframeRequests = 3 };
                    return Volatile.Read(ref switchPath) switch
                    {
                        // Keep the injected intervals independent of real Auto recovery probes.
                        1 => sample with { Transport = udp ? "UDP" : "TCP/TLS", TransportRevision = int.MaxValue - 1 },
                        2 => sample with { Transport = udp ? "TCP/TLS" : "UDP", TransportRevision = int.MaxValue, Network = null },
                        _ => sample
                    };
                };
                var bar = window._sessionToolbar;
                await Until(() => bar.StatisticsAction.IsEnabled &&
                    !bar.MediaRateText.Contains('—') && bar.ConnectionTimingText.Contains(" ms"));
                if (!bar.StatisticsHudAction.IsEnabled || bar.StatisticsHud.Visibility != Visibility.Collapsed)
                    throw new IOException("Live connection statistics must be available and off by default");
                bool wasFullScreen = window._fullScreen;
                if (!wasFullScreen) window.ToggleFullScreen();
                double regularHeight = bar.Height;
                bar.StatisticsHudAction.IsChecked = true;
                if (bar.StatisticsHud.Visibility != Visibility.Visible || bar.Height <= regularHeight)
                    throw new IOException($"Enabling live statistics did not expand the fullscreen toolbar ({bar.StatisticsHud.Visibility}, {regularHeight} → {bar.Height})");
                if (!bar.StatisticsHud.Text.Contains(bar.MediaRateText) ||
                    !bar.StatisticsHud.Text.Contains(bar.ConnectionTimingText) || !bar.StatisticsHud.Text.Contains($"累计丢包率 {0:F2}% (未采样)"))
                    throw new IOException("Live connection statistics did not show the current rate and RTT");
                bar.StatisticsHudAction.IsChecked = false;
                if (bar.StatisticsHud.Visibility != Visibility.Collapsed || bar.Height != regularHeight)
                    throw new IOException("Turning off live statistics did not restore the normal toolbar");
                if (!wasFullScreen) window.ToggleFullScreen();
                if (!bar.EndpointText.Contains("视频 直连 · 控制 直连") ||
                    !window.Title.Contains("视频 直连 · 控制 直连"))
                    throw new IOException("Active route missing from the connection bar or window title");
                bar.StatisticsAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var panel=window._statisticsWindow??throw new IOException("Panel absent after clicking the toolbar readings");
                await Until(() => panel.Updates >= 2 && panel.NetworkRttText.Text.Contains($"累计丢包率 {0:F2}% (未采样)") &&
                    panel.LatencySummary.Text.Contains("视频（收帧到提交渲染）：") &&
                    !panel.LatencySummary.Text.Contains("控制（往返）：未采集") &&
                    panel.DisplayText.Contains("Host 采集：") && !panel.DisplayText.Contains("Host 采集：未采集"));
                await Until(() => panel.LatencyTable.Children.Count == 20 &&
                    panel.LatencyTable.Children[9] is System.Windows.Controls.TextBlock videoLatency &&
                    videoLatency.Text.Contains("≈") && bar.StatisticsHud.Text.Contains("音频"));
                if (!panel.LatencySummary.Text.Contains("声音（输出缓冲等待）：") ||
                    panel.DisplayText.Contains("Viewer 控制队列") || panel.DisplayText.Contains("阶段 P50"))
                    throw new IOException("Connection information did not show the compact latency summary");
                if (!panel.DisplayText.Contains("传输帧：") || !panel.DisplayText.Contains("Viewer 画面区域：") ||
                    panel.DisplayText.Contains("传输帧：未采集") || panel.DisplayText.Contains("Viewer 画面区域：未采集"))
                    throw new IOException("Capture, transmitted frame and viewport sizes were not reported independently");
                if (panel.ActiveTab != 0 || panel.PerformanceText.IsVisible || panel.PerformanceDetails.Visibility != Visibility.Visible)
                    throw new IOException("Overview tab must be active initially with performance panel available");
                panel.SwitchToTab(3);
                panel.UpdateLayout();
                if (!panel.PerformanceText.IsVisible || !panel.PerformanceText.Text.Contains("阶段 P50") ||
                    !panel.PerformanceText.Text.Contains("关键帧请求（会话累计）：3") ||
                    !panel.PerformanceText.Text.Contains("收帧到提交渲染 P50 / P95"))
                    throw new IOException("Live performance panel did not directly show recovery or stage metrics");
                panel.SwitchToTab(0);
                if (panel.Owner != window || !panel.IsVisible ||
                    IsWindowEnabled(new System.Windows.Interop.WindowInteropHelper(window).Handle))
                    throw new IOException("Connection information did not open as an owned modal dialog");
                foreach (string label in new[] { "采样时间（UTC）", "活动 ID", "本地系统", "可用带宽：未测量", "地址：127.0.0.1:", "共享物理桌面", "控制路径 · 直连 (TCP/TLS) · IPv4" })
                    if (!panel.DisplayText.Contains(label)) throw new IOException($"Connection details missing: {label}");
                if (!udp && !oversized &&
                    (!panel.DisplayText.Contains("文件 直连 (TCP/TLS)") ||
                     !panel.DisplayText.Contains("剪贴板 直连 (TCP/TLS)")))
                    throw new IOException("The statistics dialog did not render the active file and clipboard paths");
                if (oversized && (!panel.DisplayText.Contains("文件 直连") || !panel.DisplayText.Contains("剪贴板 直连")))
                    throw new IOException("Video fallback removed the active file or clipboard path");
                string? copied = null;
                panel.WriteToClipboard = report => copied = report;
                panel.ShareReportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!panel.ShareReportButton.IsEnabled ||
                    copied is not { } shared || !shared.Contains("媒体传输") || !shared.Contains("控制往返") ||
                    new[] { "127.0.0.1", "地址：", "登录方式：", "活动 ID", "本地系统", "采样时间", "连接建立" }.Any(privateField => shared.Contains(privateField)))
                    throw new IOException("The redacted report must retain metrics without connection identifiers");
                if (!udp && !oversized && !hostWithoutUdp && !viewerWithoutUdp)
                {
                    string zipPath = Path.Combine(root, "diagnostics.zip");
                    panel.ChooseBundlePathForVerification = () => zipPath;
                    if (!panel.ExportBundleButton.IsEnabled) throw new IOException("Diagnostic bundle button is unavailable");
                    panel.ExportBundleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => File.Exists(zipPath) && panel.ExportBundleButton.IsEnabled);
                    using var zip = ZipFile.OpenRead(zipPath);
                    if (zip.Entries.Count != 4) throw new IOException("Diagnostic bundle entries missing");
                    foreach (var entry in zip.Entries)
                    {
                        using var reader = new StreamReader(entry.Open());
                        string text = reader.ReadToEnd();
                        if (text.Contains("127.0.0.1") || text.Contains(pin) || text.Contains(token))
                            throw new IOException("Connection secrets exported in diagnostic bundle");
                    }
                    Console.WriteLine("PASS statistics dialog exported a local diagnostic ZIP without connection credentials");
                }
                panel.SwitchToTab(1);
                panel.UpdateLayout();
                if (panel.NetworkTopologyCanvas.Children.Count == 0)
                    throw new IOException("Network topology diagram did not render any visual elements");
                panel.SwitchToTab(2);
                panel.UpdateLayout();
                if (!panel.IsVisible || !panel.ReportText.IsVisible) throw new IOException("Switching to details tab did not display connection details");
                panel.SwitchToTab(0);
                if (!panel.DiagnosticReport.Contains("Viewer 控制队列") || !panel.DiagnosticReport.Contains("已合并鼠标移动") || !panel.DiagnosticReport.Contains("队列满时丢弃移动：0 条"))
                    throw new IOException("Control queue depth and coalesced mouse moves were not displayed");
                if(!panel.DiagnosticReport.Contains("Present 调用不代表屏幕已显示")||!panel.DiagnosticReport.Contains("不含 TLS")||!panel.DiagnosticReport.Contains("P95 不相加")||!panel.DiagnosticReport.Contains("控制往返"))throw new IOException("Statistics units/provenance missing");
                var snapshot=actual();if(snapshot.Pipeline.Frames<=0||snapshot.Pipeline.ApplicationBytes<=0||Enumerable.All<StageTiming>(snapshot.Pipeline.Stages, stage=>stage.Name!="capture"))throw new IOException("Live frame/timing samples absent");
                if (snapshot.Transport != (udp ? "UDP" : "TCP/TLS") || (
                    (snapshot.HostQueue is not { IsValid: true } || !panel.DiagnosticReport.Contains("Host 已编码队列") || !panel.DiagnosticReport.Contains("队列丢弃"))))
                    throw new IOException("Host queue statistics missing or wrong negotiated transport");
                switch (udp)
                {
                    case true when (snapshot.Network is not { Quic: not null, Frames.FrameArrivalJitterMs: not null } ||
                                    !panel.DiagnosticReport.Contains("QUIC RTT") || !panel.DiagnosticReport.Contains("含发送端跳帧") ||
                                    !panel.DiagnosticReport.Contains("视频帧到达抖动") || !panel.DiagnosticReport.Contains("UDP 接收队列丢弃")):
                        throw new IOException("UDP statistics or measurement scope missing");
                    case false when (snapshot.Network is not null || panel.DiagnosticReport.Contains("QUIC RTT")):
                        throw new IOException("TCP session displayed UDP-only measurements");
                }

                if (oversized)
                {
                    await Until(() => panel.DisplayText.Contains("视频帧超出 UDP 上限后回退"));
                    if (actual().Fallback != "udp-frame-too-large") throw new IOException("Host fallback reason missing from WPF statistics");
                    Console.WriteLine("PASS WPF shows the authenticated oversized UDP frame fallback reason");
                }
                if (hostWithoutUdp)
                {
                    if (snapshot.Fallback != "udp-not-offered" || !panel.DisplayText.Contains("Host 未提供 UDP"))
                        throw new IOException("The Auto Viewer did not diagnose the Host's TCP media path");
                    Console.WriteLine("PASS WPF Auto Viewer shows that the Host did not offer UDP while TCP video continues");
                }
                if (viewerWithoutUdp)
                {
                    if (snapshot.Fallback != "udp-local-unavailable" || !panel.DisplayText.Contains("本机 UDP 不可用"))
                        throw new IOException("Missing local MsQuic did not select TCP before UDP negotiation");
                    Console.WriteLine("PASS WPF Auto selected TCP and reported the missing local UDP runtime");
                }
                panel.SwitchToTab(0);
                panel.UpdateLayout();await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);var content=(FrameworkElement)panel.Content;var bitmap=new RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);bitmap.Render(content);byte[] pixels=new byte[bitmap.PixelWidth*bitmap.PixelHeight*4];bitmap.CopyPixels(pixels,bitmap.PixelWidth*4,0);if(!pixels.Where((_,index)=>index%4==3).Any(value=>value>0)||!pixels.Where((_,index)=>index%4==0).Any(value=>value>0&&value<250))throw new IOException("Statistics rendered no readable content");var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using(var output=File.Create(Path.Combine(root,"statistics.png")))png.Save(output);
                string nextTransport = udp ? "TCP/TLS" : "UDP";
                await Until(()=>!panel.DisplayText.Contains("媒体应用数据：等待下一次采样"));
                Volatile.Write(ref switchPath,1);
                await Until(()=>panel.DisplayText.Contains("媒体应用数据：等待下一次采样"));
                await Until(()=>!panel.DisplayText.Contains("媒体应用数据：等待下一次采样"));
                Volatile.Write(ref switchPath,2);
                await Until(()=>panel.DisplayText.Contains($"媒体传输：{nextTransport}"));
                if (!panel.DisplayText.Contains("媒体应用数据：等待下一次采样"))
                    throw new IOException("Statistics attributed a mixed-path interval to the new transport");
                await Until(()=>!panel.DisplayText.Contains("媒体应用数据：等待下一次采样"));
                panel.Close();await panel.Completion;int stopped=snapshots;await Task.Delay(1100,timeout.Token);if(snapshots!=stopped||window._statisticsWindow is not null)throw new IOException("Closed panel continued sampling");
                window._statisticsSource=()=>throw new IOException("private statistics diagnostic fixture");window.OpenStatistics();var failed=window._statisticsWindow!;await Until(()=>failed.DisplayText.Contains("统计暂不可用"));int frames=window._smokeFrames;await Until(()=>window._smokeFrames>frames);failed.Close();await failed.Completion;
                window._statisticsSource=actual;window.OpenStatistics();var last=window._statisticsWindow!;await Until(()=>last.Updates>0);window.StopConnection();await running;await last.Completion;
                if(window._statisticsSource is not null||window._toolbarStatisticsSource is not null||window._statisticsWindow is not null)throw new IOException("Statistics survived disconnect");
                if(window._lastChannelTraffic is not { Control: { ReadBytes: > 0, WrittenBytes: > 0 }, VideoReceivedBytes: > 0,
                    Clipboard: { ReadBytes: > 0, WrittenBytes: > 0 } } traffic ||
                    traffic.VideoReceivedBytes < snapshot.Pipeline.ApplicationBytes)
                    throw new IOException("Final application channel counters missing or regressed");
                Console.WriteLine("PASS Viewer final channel_traffic " + traffic.Report());
                Console.WriteLine("PASS actual WPF statistics/Host/TLS: explicit menu, live frame/byte/stage/RTT samples, labeled application vs physical timing, close stops sampling, diagnostic failure preserves video and disconnect joins owned panel; synthetic source/CPU renderer only");window.Close();app.Shutdown();
            }
            catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;window.StopConnection();if(running is not null)try{await running;}catch{}window.Close();app.Shutdown(1);}
        };
        try
        {
            app.Run(window);
            host.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            string output = logs.GetAwaiter().GetResult();
            if (host.ExitCode != 0 || !output.Contains("native_live_resources=0"))
                throw new IOException("Statistics Host cleanup missing");
            if (udp && Environment.GetEnvironmentVariable("RELAXDESK_QUIC_DSCP") == "34")
            {
                if (!output.Contains("quic_dscp requested=34 effective=34"))
                    throw new IOException("The Host did not apply DSCP 34 to the active QUIC media connection");
                Console.WriteLine("PASS Host applied DSCP 34 to the pinned QUIC media connection");
            }
        }
        finally{if(!host.HasExited)host.Kill(true);}
    }
}
