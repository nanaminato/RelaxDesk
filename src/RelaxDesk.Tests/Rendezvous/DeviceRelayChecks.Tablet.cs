#if WINDOWS
using System.Diagnostics;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    private sealed partial class RealHostHarness
    {
        private async Task DrainFixture()
        {
            while (await _process.StandardOutput.ReadLineAsync(_ct) is { } line)
                if (line.StartsWith("lab_sample ", StringComparison.Ordinal))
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
            string lan = Environment.GetEnvironmentVariable("RD_LAB_LAN")!;
            string files = $"run-as {package} ";
            await Adb(files + "mkdir -p files");
            await Adb(files + "rm -f files/report");
            await Adb(files + "\"sh -c 'cat > files/request'\"",
                string.Join('\n', lan, _fingerprint, _user, _password, lab.Window, lab.Delay, lab.Target, lab.Seconds, lab.RepairPercent, lab.Striped, lab.Chart));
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
