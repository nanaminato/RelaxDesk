using Avalonia.Media;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using System.Runtime.InteropServices;
using RelaxDesk.Core;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class StatisticsWindow
{
    private AudioStreamSession? _lastAudio;
    private long _lastBytes;
    private double _lastTime;

    private void Update(PipelineSnapshot pipeline, SessionClient client, DesktopAttempt attempt,
        NetworkDiagnosticRecorder recorder, string endpoint, DateTimeOffset connected)
    {
        var transport = client.Video.TransportName;
        var revision = client.VideoTransportRevision;
        var rate = _transport == transport && _revision == revision ? PipelineRate.Between(_previous, pipeline) : null;
        _previous = pipeline;
        _revision = revision;
        _transport = transport;
        var paths = client.ReadConfirmedPaths();
        var active = paths ?? client.ReadSessionPaths();
        var latency = client.Latency;
        var rtt = latency.Read(LatencyStage.Rtt, currentOnly: true).Current;
        var video = latency.Read(LatencyStage.Video, currentOnly: true).Current;
        var network = client.ReadVideoNetworkStatistics();
        var queue = client.HostVideoQueue;
        var missing = Strings.Get("Ui.SessionStatistics.Text328");
        var presented = attempt.VideoPath.Read();
        var diagnostic = presented is { } frame ? PresentedVideoDiagnostic.From(frame) : null;
        var (clientWidth, clientHeight) = attempt.PresentationSize;
        VideoPixelSize? presentation = clientWidth > 0 && clientHeight > 0 ? new(clientWidth, clientHeight) : null;
        int width = diagnostic?.Width ?? attempt.FrameWidth, height = diagnostic?.Height ?? attempt.FrameHeight;
        var size = width == 0 ? "—" : $"{width} × {height}";
        var codec = presented?.CompactLabel();
        var compact = active.CompactActivePaths();
        _path.Text = string.IsNullOrEmpty(codec) ? compact : $"{compact} · {codec}";
        var lastRtt = rtt is null ? Strings.Get("Ui.SessionStatistics.Text406") :
            rtt < 1 ? Strings.Get("Ui.SessionStatistics.Text182") : $"{rtt:F1} ms";
        _summary.Text = Strings.Format("Ui.SessionStatistics.Text057", active.Describe(includeTransport: true), lastRtt);
        _values[0].Text = rate is null ? "—" : $"{rate.FramesPerSecond:F1}";
        _values[1].Text = rate is null ? "—" : $"{rate.ApplicationMegabitsPerSecond:F2} Mb/s";
        _values[2].Text = rtt is null ? "—" : lastRtt;
        _values[3].Text = LatencyReading.Ms(video, true);
        _notes[0].Text = string.IsNullOrEmpty(codec) ? size : $"{size} · {codec}";
        _notes[1].Text = compact;
        _notes[2].Text = transport;
        _notes[3].Text = Strings.Get("Latency.Audio") + " " + LatencyReading.Ms(latency.Read(LatencyStage.Audio, currentOnly: true).Current, true);
        _networkRate.Text = $"RTT {_values[2].Text} · {PacketLossDisplay.Format(client.PacketLossPercent, Strings.Get)}";
        _latency.Add(rtt, video);
        _throughput.Add(rate?.FramesPerSecond, rate?.ApplicationMegabitsPerSecond);
        for (int i = 0; i < _readings.GetLength(0); i++)
        {
            var fields = latency.Row((LatencyStage)i, Strings.Get);
            for (int j = 0; j < fields.Length; j++) _readings[i, j].Text = fields[j];
        }
        var route = active.Preference.HasValue ? active.Details(Strings.Get) : active.CompactActivePaths();
        var media = route + "\n" + attempt.Paths + "\n" +
            Strings.Format("Ui.SessionStatistics.Text429", transport, _values[2].Text, _values[1].Text, _values[0].Text);
        if (attempt.Playback is { } sound)
        {
            var udpAudio = client.AudioUsesDatagrams ? client.AudioDatagrams?.ReadStatistics() : null;
            var protocol = udpAudio is not null ? "QUIC Datagram" :
                client.AudioRecoveryCount == 0 && client.AudioUsesQuic ? "QUIC Stream" : "TCP/TLS";
            double seconds = pipeline.ElapsedSeconds - _lastTime;
            long bytes = sound.PayloadBytes;
            var audioRate = _lastAudio == sound && seconds > 0 && bytes >= _lastBytes
                ? $"{(bytes - _lastBytes) * 8d / seconds / 1000:F1} kbit/s" : missing;
            media += Strings.Format("Viewer.AudioStatistics", client.SystemAudioOpusBitrate == 0 ? "PCM" : "Opus",
                protocol, audioRate, sound.BufferedFrames * 1000d / AudioProtocol.Rate + (udpAudio?.BufferedMs ?? 0),
                sound.LateFrames, sound.DeviceRecoveries, client.AudioRecoveryCount, Stage("audio_video_submit_skew")) + "\n";
            if (client.HostAudioQueue is { } audioQueue)
                media += Strings.Format("Viewer.AudioSendQueue", audioQueue.Packets, audioQueue.Dropped) + "\n";
            _lastAudio = sound;
            _lastBytes = bytes;
            _lastTime = pipeline.ElapsedSeconds;
        }
        else _lastAudio = null;
        string extras = "";
        if (network is { } udp)
        {
            var seen = (double)udp.Frames.DeliveredFrames + udp.Frames.MissingFrames;
            var gaps = seen == 0 ? Strings.Get("Ui.SessionStatistics.Text406") : $"{udp.Frames.MissingFrames * 100d / seen:F1}%";
            extras += Strings.Format("Ui.SessionStatistics.Text050", gaps, udp.Frames.ReassemblyDepth, udp.Frames.DiscardedAssemblies);
            if (udp.Frames.FrameArrivalJitterMs is double jitter) extras += Strings.Format("Ui.SessionStatistics.Text439", jitter);
            if (client.PacketLossPercent is double loss) extras += Strings.Format("Ui.SessionStatistics.Text026", loss);
            if (udp.Quic is { } path)
                extras += Strings.Format("Ui.SessionStatistics.Text040", path.RttMicroseconds / 1000d,
                    path.RttVariationMicroseconds == uint.MaxValue ? missing : $"{path.RttVariationMicroseconds / 1000d:F2} ms");
        }
        if (queue is not null) extras += Strings.Format("Ui.SessionStatistics.Text030", queue.Depth, queue.Dropped);
        var current = client.ReadSessionPaths();
        var diag = recorder.Snapshot(current, paths, client.VideoFallback);
        _topology.ShowPaths(active);
        var tone = diag.EvaluateTone(rtt ?? double.NaN, network);
        _health.Text = Strings.Get("NetworkDiag.Tone" + tone);
        var color = tone switch
        {
            NetworkHealthTone.Optimal => "#0BA84A",
            NetworkHealthTone.Good => "#2885D9",
            NetworkHealthTone.Degraded => "#D98500",
            _ => "#8795A8"
        };
        _dot.Background = Brush.Parse(color);
        _halo.Background = Brush.Parse("#20" + color[1..]);
        _probeCounts.Text = $"{diag.ProbeCount} / {diag.QueryCount}";
        bool[] approved = [diag.DirectRecoveryApproved, diag.IceRecoveryApproved, diag.RelayRecoveryApproved, diag.ControlRecoveryApproved];
        for (int i = 0; i < approved.Length; i++)
        {
            var (chip, dot) = _chips[i];
            chip.BorderBrush = approved[i] ? Brush.Parse("#0BA84A") : _header.BorderBrush;
            chip.Background = approved[i] ? Brush.Parse("#100BA84A") : _diagram.Background;
            dot.Background = Brush.Parse(approved[i] ? "#0BA84A" : "#94A3B8");
        }
        static string Enabled(bool value) => Strings.Get(value ? "NetworkDiag.Enabled" : "NetworkDiag.Disabled");
        var routing = Strings.Format("NetworkDiag.RouteSummary", current.Control, paths?.Video.ToString() ?? Strings.Get("NetworkDiag.Unconfirmed"),
            current.Video, diag.ProbeCount, diag.QueryCount, diag.ControlSelectionReason ?? missing) + "\n" +
            Strings.Format("NetworkDiag.RecoverySummary", Enabled(diag.DirectRecoveryApproved), Enabled(diag.IceRecoveryApproved),
                Enabled(diag.RelayRecoveryApproved), Enabled(diag.ControlRecoveryApproved), diag.RecoveryAttempts) + "\n";
        var trace = diag.FormatTimeline();
        _network.Text = media + extras + routing;
        _timeline.Text =
            (string.IsNullOrWhiteSpace(trace) ? Strings.Get("Stats.NoNetworkDiag") : trace);
        var videoDetails = Strings.Format("Ui.SessionStatistics.Text384", size, client.InputVersion, client.DisplayVersion, client.VideoVersion) +
            Strings.Format("Ui.SessionStatistics.Text130", string.Join(", ", client.Features)) +
            Strings.Get(attempt.ClipboardActive ? "Desktop.ClipboardOn" : "Desktop.ClipboardOff");
        string FormatSize(VideoPixelSize? value) => value is null ? missing : $"{value.Width} × {value.Height}";
        var sizes = Strings.Format("Viewer.VideoPipelineSizes", FormatSize(diagnostic?.CaptureSize), size, FormatSize(presentation));
        videoDetails += "\n" + presented?.Format() + "\n" + sizes;
        _details.Text = Strings.Format("Ui.SessionStatistics.Text499", DateTimeOffset.UtcNow, connected.UtcDateTime) +
            Strings.Format("Ui.SessionStatistics.Text374", _id, BuildIdentity.Display, RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSDescription) +
            media + Strings.Format("Ui.SessionStatistics.Text477", endpoint, Strings.Get("Viewer.AuthModePassword")) + videoDetails;
        string Stage(string name)
        {
            var stage = pipeline.Stages.FirstOrDefault(value => value.Name == name);
            return stage is null ? missing : $"{stage.P50Milliseconds:F2} / {stage.P95Milliseconds:F2} ms  (n={stage.Samples})";
        }
        var total = (double)pipeline.Frames + pipeline.Dropped;
        long cpu = attempt.BitmapFrames, gpu = Math.Max(0, attempt.Submitted - cpu);
        var stages = new[] { LatencyStage.Capture, LatencyStage.Encode, LatencyStage.Transit, LatencyStage.Render, LatencyStage.AudioQueue };
        var timings = stages.Select(stage => latency.Row(stage, Strings.Get))
            .Select(row => $"{row[0]}   {row[2]} / {row[3]}");
        _performance.Text = $"{Strings.Get("Latency.Stages")} · {Strings.Get("Latency.Mean")} / P95\n" +
            string.Join("\n", timings) + "\n\n" +
            Strings.Format("Viewer.PerformanceRecovery", attempt.KeyframeRequests, Stage("video_submit_latency")) +
            "\n\n" + Strings.Format("Ui.SessionStatistics.Text177", extras, attempt.Received, pipeline.Frames,
            gpu, cpu, attempt.ControlDepth, attempt.CoalescedMoves, attempt.DroppedMoves, pipeline.Dropped, pipeline.QueueDepth,
            total > 0 ? $"{pipeline.Dropped * 100d / total:F1}%" : missing, attempt.ReadbackBytes / 1048576d, attempt.RendererCount,
            pipeline.CpuPercent is { } load ? $"{load:F1}%" : missing,
            pipeline.WorkingSetBytes is { } memory ? $"{memory / 1048576d:F1} MiB" : missing,
            Stage("control_rtt"), Stage("input_queue"), Stage("control_queue"), Stage("capture"), Stage("encode"),
            Stage("decode"), Stage("render_submit"), Stage("gpu_draw_submit"), Stage("present_call"),
            Stage("decode_to_render_submit"), Stage("frame_interval"), PipelineMetrics.SampleLimit, pipeline.InvalidSamples);
        string Mean(string name) => pipeline.Stages.FirstOrDefault(stage => stage.Name == name)?.RecentMeanMilliseconds
            is double ms ? $"{ms:F1} ms" : missing;
        _averages.Text = Strings.Format("Viewer.ConnectionAverageLatencies",
            Mean("video_submit_latency"), Mean("control_rtt"), Mean("audio_output_queue"));
        _performance.Text += "\n\n" + _averages.Text;
        FullReport = _details.Text + "\n\n" + _performance.Text + "\n\n" + routing + trace;
        ShareReport = media + presented?.Format(includeEncoderName: false) + "\n" + sizes + "\n" + _performance.Text;
        Sample = new(pipeline, attempt.Received, gpu, cpu, attempt.ReadbackBytes, width, height, paths, queue, network, rtt,
            diagnostic, attempt.KeyframeRequests, presentation);
    }
}
