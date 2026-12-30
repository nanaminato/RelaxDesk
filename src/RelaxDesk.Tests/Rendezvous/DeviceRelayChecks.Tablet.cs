#if WINDOWS
using System.Diagnostics;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    internal static int AndroidPathTransport { get; set; }

    private sealed partial class RealHostHarness
    {
        private async Task MeasureAndroidPathAsync(string scenario)
        {
            const string package = "com.relaxdesk.test.relayheaders";
            async Task<string> Adb(string command, string? input = null)
            {
                var info = new ProcessStartInfo("adb", $"-t {AndroidPathTransport} {command}")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                using var process = Process.Start(info)!;
                if (input is not null) await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
                string text = await process.StandardOutput.ReadToEndAsync(_ct);
                await process.WaitForExitAsync(_ct);
                if (process.ExitCode != 0) throw new IOException("Android path fixture bridge failed");
                return text.Trim();
            }

            if (scenario == "control" && await Adb("shell getprop ro.kernel.qemu") != "1")
                throw new IOException("Direct gateway test requires the Android emulator");
            string run = $"shell run-as {package} ";
            string mapping = $"tcp:{_settings.Origin.Port}";
            await Adb($"reverse --no-rebind {mapping} {mapping}");
            try
            {
                await Adb(run + "mkdir -p files");
                await Adb(run + "test ! -f files/path-report");
                // Only ephemeral loopback credentials go into the debug app's private storage.
                await Adb(run + "\"sh -c 'cat > files/path-request'\"", string.Join('\n',
                    System.Text.Json.JsonSerializer.Serialize(_route), scenario, _endpoint.Port,
                    Convert.ToBase64String(_viewerKey.ExportPkcs8PrivateKey()), _password));
                await Adb($"shell am start -W -n {package}/.PathProbe");
                for (int i = 0; i < 125; i++)
                {
                    await Task.Delay(450, _ct);
                    var report = await Adb(run + "\"sh -c 'if test -f files/path-report; then cat files/path-report; fi'\"");
                    if (report.Length == 0) continue;
                    Console.WriteLine(report);
                    if (!report.Contains("PASS video=")) throw new IOException("Android recovery failed");
                    await EventAsync("session-ended", rejectApproval: true);
                    if (_inputCount != 1) throw new IOException("Android input did not arrive exactly once");
                    return;
                }
                throw new TimeoutException("Android path probe did not finish");
            }
            finally { await Adb($"reverse --remove {mapping}"); }
        }

        private async Task DrainFixture()
        {
            while (await _process.StandardOutput.ReadLineAsync(_ct) is { } line)
                if (line.StartsWith("lab_sample ", StringComparison.Ordinal) || line.StartsWith("lab_blur ", StringComparison.Ordinal))
                    Console.WriteLine(line);
        }

        private async Task MeasureTablet(VideoLab lab)
        {
            const string package = "com.relaxdesk.viewer.videolab";
            string transport = int.Parse(Environment.GetEnvironmentVariable("RD_VIDEO_ADB")!).ToString();
            async Task<string> Adb(string command, string? input = null)
            {
                var info = new ProcessStartInfo("adb", $"-t {transport} shell {command}")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                using var process = Process.Start(info)!;
                if (input is not null) await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
                string text = await process.StandardOutput.ReadToEndAsync(_ct);
                await process.WaitForExitAsync(_ct);
                if (process.ExitCode != 0) throw new IOException("QA device bridge failed");
                return text.Trim();
            }
            string? ticket = Environment.GetEnvironmentVariable("RD_LAB_USB_TICKET");
            string lan = ticket is null ? Environment.GetEnvironmentVariable("RD_LAB_LAN")! : "127.0.0.1";
            string files = $"run-as {package} ";
            await Adb(files + "mkdir -p files");
            await Adb(files + "rm -f files/report");
            await Adb(files + "\"sh -c 'cat > files/request'\"",
                string.Join('\n', lan, _fingerprint, _user, _password, lab.Window, lab.Delay, lab.Target, lab.Seconds, lab.RepairPercent, lab.Striped, lab.Chart, lab.Blur,
                    lab.AutoPath ? "auto" : "udp", ticket ?? "", lab.LegacyQueue));
            await Adb($"am start --user 0 -n {package}/.Run");

            async Task<string> Result()
            {
                while (true)
                {
                    await Task.Delay(450, _ct);
                    var text = await Adb(files + "\"sh -c 'if test -f files/report; then cat files/report; fi'\"");
                    if (text.StartsWith("FAIL ")) throw new IOException(text);
                    if (text.StartsWith("VIDEO ")) return text;
                }
            }
            var result = Result();
            var approval = EventAsync("approval-request");
            if (await Task.WhenAny(result, approval) == result) throw new IOException(await result);
            var request = await approval;
            if (request.GetProperty("clientPlatform").GetString() != "Android" ||
                !request.GetProperty("passwordLogin").GetBoolean()) throw new IOException("Unexpected test peer");
            await SendAsync("APPROVE " + request.GetProperty("sessionId").GetString());
            _ = DrainFixture();
            Console.WriteLine(await result);
        }
    }
}
#endif
