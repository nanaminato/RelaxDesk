using Avalonia.Controls;
using Avalonia.VisualTree;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using System.IO.Compression;
using System.Text.Json;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class StatisticsWindow
{
    internal async Task Verify(string directory, string address, string password, string pin, CancellationToken token)
    {
        while (Updates < 2) await Task.Delay(25, token);
        if (Sample is not { Pipeline.Frames: > 0, Width: > 0, Height: > 0 } sample ||
            _tabs.Items.Count != 4 || _values[0].Text == "—" || FullReport?.Contains(address) != true ||
            string.IsNullOrWhiteSpace(ShareReport) || !ShareReport.Contains("P95"))
            throw new IOException("Incomplete statistics sample");
        if (_address.Text?.Contains(address) != true || string.IsNullOrWhiteSpace(_path.Text) ||
            _notes.Any(note => string.IsNullOrWhiteSpace(note.Text)) || _chips.Count != 4 ||
            _performance.Text?.Contains(Strings.Get("Latency.Stages")) != true)
            throw new IOException("Incomplete statistics header, metrics or latency stages");
        const string encoderName = "fixture-private-encoder";
        if (!FullReport.Contains(encoderName) || sample.PresentedVideo is not { Sequence: 1, Encoder.FrameRateLimit: 30,
                CaptureSize: { Width: 320, Height: 180 } } || sample.PresentationSize is not { Width: > 0, Height: > 0 })
            throw new IOException("Late encoder status did not match the submitted frame");
        bool Sensitive(string text) => new[] { address, password, pin, _id, encoderName }.Any(text.Contains);
        if (Sensitive(ShareReport) || FullReport.Contains(password) || FullReport.Contains(pin))
            throw new IOException("Sensitive diagnostic text");
        Width = 430;
        for (int i = 0; i < 4; i++)
        {
            _tabs.SelectedIndex = i;
            await Task.Delay(60, token);
            if (i == 1)
            {
                void CheckPath(SessionPaths paths, int lanes, bool relay)
                {
                    _topology.ShowPaths(paths);
                    var nodes = _topology.GetVisualDescendants().OfType<TextBlock>();
                    if (_topology.Children.OfType<Avalonia.Controls.Shapes.Path>().Count() != lanes ||
                        nodes.Any(n => n.Text == Strings.Get("NetworkDiag.NodeRelay")) != relay ||
                        _topology.Bounds.Width < 200)
                        throw new IOException("Incorrect connection topology");
                }
                CheckPath(new(SessionPath.DirectTcp, SessionPath.DirectTcp), 1, false);
                CheckPath(new(SessionPath.Relay, SessionPath.Relay), 1, true);
                CheckPath(new(SessionPath.PeerQuic, SessionPath.Relay), 2, true);
                CheckPath(new(SessionPath.DirectQuic, SessionPath.DirectTcp), 2, false);
                if (sample.Paths.HasValue) _topology.ShowPaths(sample.Paths.Value);
            }
            if (_tabs.SelectedIndex != i || _tabs.Bounds.Height < 100 ||
                _close.Bounds.Width < 1 || _actions.Bounds.Width > Bounds.Width ||
                _tabs.Items.OfType<TabItem>().Any(tab => tab.Bounds.Width < 1)) throw new IOException("Statistics tab layout failed");
        }
        var path = Path.Combine(directory, "statistics.zip");
        await SaveBundle(path, sample);
        using var archive = ZipFile.OpenRead(path);
        foreach (var name in new[] { "system.json", "session.json", "viewer-events.json", "codec-capabilities.json" })
        {
            var entry = archive.GetEntry(name) ?? throw new IOException("Missing diagnostic entry");
            using var reader = new StreamReader(entry.Open());
            var text = await reader.ReadToEndAsync(token);
            using var document = JsonDocument.Parse(text);
            if (Sensitive(text)) throw new IOException("Sensitive diagnostic bundle");
            if (name == "session.json" && document.RootElement.GetProperty("presentedVideo")
                .GetProperty("encoder").GetProperty("frameRateLimit").GetInt32() != 30)
                throw new IOException("Structured encoder statistics missing from diagnostic bundle");
            if (name == "viewer-events.json" && !text.Contains("Connected"))
                throw new IOException("Missing correlated session events");
        }
    }
}
