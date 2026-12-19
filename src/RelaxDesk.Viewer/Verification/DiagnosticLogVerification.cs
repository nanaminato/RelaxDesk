using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Verification;

internal static class DiagnosticLogVerification
{
    public static void Run(Application app, string directory)
    {
        string root = Path.Combine(Path.GetFullPath(directory), "viewer-diagnostic-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var log = new DiagnosticFileLog(Path.Combine(root, "viewer.log")); ViewerSessionLog.VerifyAt(log);
        var window = new Window { Width = 400, Height = 180, Content = new TextBlock { Text = "Diagnostic verification" } };
        window.Loaded += async (_, _) =>
        {
            try
            {
                string secret = "fixture-credential-" + Guid.NewGuid().ToString("N");
                using var scope = DiagnosticCorrelation.Begin(); string id = DiagnosticCorrelation.Current;
                ViewerSessionLog.Record("connection-error", new IOException(secret));
                var traffic = new SessionTrafficSnapshot(new(1, 2), 3, new(4, 5), new(6, 7), new(8, 9));
                ViewerSessionLog.Record("channel_traffic " + traffic.Report());
                bool dispatched = false; await window.Dispatcher.InvokeAsync(() => dispatched = true);
                if (!dispatched || !await log.Flush()) throw new IOException("Diagnostic path blocked WPF dispatcher");
                string text = File.ReadAllText(log.FilePath);
                if (text.Contains(secret) || !text.Contains("correlation_id=" + id) || !text.Contains("error_type=IOException") || !text.Contains("hresult=0x"))
                    throw new IOException("Viewer diagnostic privacy/correlation fields failed");
                if (!text.Contains("operation=channel_traffic " + traffic.Report()))
                    throw new IOException("Viewer diagnostic log dropped channel byte fields");
                using (var held = new FileStream(log.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    ViewerSessionLog.Record("connection-error", new IOException(secret));
                    dispatched = false; await window.Dispatcher.InvokeAsync(() => dispatched = true);
                    if (!dispatched || !await log.Flush() || log.FileFailures == 0) throw new IOException("Locked diagnostic file affected UI/isolation");
                }
                ViewerSessionLog.Record("disconnect");
                if (!await log.Flush() || !File.ReadAllText(log.FilePath).Contains("operation=disconnect")) throw new IOException("Viewer logging did not recover");
                Exception capturedCrash;
                try { throw new FileNotFoundException(secret, new FileNotFoundException(secret)); }
                catch (Exception thrown) { capturedCrash = thrown; }
                ViewerSessionLog.RecordUnhandled("dispatcher", capturedCrash, terminating: true);
                ViewerSessionLog.RecordUnhandled("appdomain", capturedCrash, terminating: true);
                string crashLog = File.ReadAllText(log.FilePath);
                if (crashLog.Contains(secret) || !crashLog.Contains("operation=unhandled-exception source=dispatcher terminating=True") ||
                    !crashLog.Contains("error_type=System.IO.FileNotFoundException") || !crashLog.Contains("inner_type=System.IO.FileNotFoundException") ||
                    !crashLog.Contains("stack="))
                    throw new IOException("Viewer unhandled exception logging failed privacy or stack capture contracts");
                if (crashLog.Contains("operation=unhandled-exception source=appdomain"))
                    throw new IOException("Viewer unhandled exception logging duplicated the same exception across handlers");
                ViewerSessionLog.Record($"pipeline-failure path={secret}", new IOException(secret));
                using (DiagnosticCorrelation.Begin()) ViewerSessionLog.Record("gpu-occluded");
                if (!await log.Flush()) throw new IOException("Bundle log fixture did not flush");
                string zipPath = Path.Combine(root, "diagnostics.zip");
                var sample = new SessionDiagnosticSample(new(3, 6, 1, 0, 0, null, null, 0, []), 3, 2, 1, 0, 640, 360, null, null);
                await Task.Run(() => SessionDiagnosticBundle.Write(zipPath, sample, id, log.FilePath,
                    () => throw new ExternalException(secret)));
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var entries = zip.Entries.ToDictionary(entry => entry.Name, entry =>
                    {
                        using var reader = new StreamReader(entry.Open());
                        return reader.ReadToEnd();
                    });
                    if (!entries.Keys.ToHashSet().SetEquals(["system.json", "session.json", "viewer-events.json", "codec-capabilities.json"]) ||
                        entries.Values.Any(content => content.Contains(secret) || content.Contains(id)))
                        throw new IOException("Bundle exposed private fields or unexpected files");
                    using var events = JsonDocument.Parse(entries["viewer-events.json"]);
                    string?[] eventNames = events.RootElement.GetProperty("records").EnumerateArray()
                        .Select(item => item.GetProperty("eventName").GetString()).ToArray();
                    if (!eventNames.Contains("pipeline-failure") || eventNames.Contains("gpu-occluded") || eventNames.Contains("disconnect"))
                        throw new IOException("Bundle accepted unapproved events or events from another session");
                    using var codec = JsonDocument.Parse(entries["codec-capabilities.json"]);
                    if (codec.RootElement.GetProperty("status").GetString() != "unavailable")
                        throw new IOException("Bundle did not preserve data when codec detection failed");
                }
                Console.WriteLine("PASS WPF diagnostic logging and ZIP contracts: dispatcher progress, locked-file recovery, session-scoped safe events, credential exclusion and codec-probe degradation");
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { window.Close(); }
        };
        app.Run(window);
    }
}
