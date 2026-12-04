using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ComputerManagerWindow
{
    internal static void VerifySessions(Application app, string hostExecutable, string output)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var ct = deadline.Token;
        string root = Path.Combine(Path.GetFullPath(output), "device-sessions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var window = new ComputerManagerWindow(root);
        window.sessions.ConfigureWindowForVerification = viewer => viewer.ConfigureManagedSessionFixture();
        var hosts = new List<(Process Process, Task Events, SavedComputer Device)>();
        string password = Guid.NewGuid().ToString("N");
        const string user = "session-fixture";

        async Task<SavedComputer> StartHost(string name, ViewerPreferences preferences)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var endpoint = new ConnectionEndpoint("127.0.0.1", port);
            var info = new ProcessStartInfo(Path.GetFullPath(hostExecutable))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "--shell", endpoint.Address, port.ToString(), "test-deflate" })
                info.ArgumentList.Add(arg);
            info.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
            var process = Process.Start(info) ?? throw new IOException("Session fixture did not start");
            var device = new SavedComputer(Guid.NewGuid(), name, endpoint, null, user, preferences, null, false, DateTimeOffset.UtcNow);
            var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var events = Respond();
            hosts.Add((process, events, device));
            await listening.Task.WaitAsync(ct);
            return device;

            async Task Respond()
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
                {
                    if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                    using var message = JsonDocument.Parse(line["RD_EVENT ".Length..]);
                    var data = message.RootElement;
                    switch (data.GetProperty("type").GetString())
                    {
                        case "listening" when !listening.Task.IsCompleted:
                            PasswordLoginSettings.SaveServerPin(device.TrustKey, data.GetProperty("serverFingerprint").GetString()!);
                            listening.TrySetResult();
                            break;
                        case "approval-request":
                            await process.StandardInput.WriteLineAsync("APPROVE " + data.GetProperty("sessionId").GetString()).ConfigureAwait(false);
                            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                            break;
                    }
                }
                if (!listening.Task.IsCompleted)
                    listening.TrySetException(new IOException("Host closed: " + await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false)));
            }
        }

        async Task Until(Func<bool> condition)
        {
            while (!condition())
            {
                foreach (var fixture in hosts)
                    if (window.sessions.Phase(fixture.Device.Id) == ConnectionPhase.Failed)
                        throw new IOException(app.Windows.OfType<ViewerWindow>().FirstOrDefault(view => view.Title == fixture.Device.Name)?.ConnectionMessage
                            ?? "Fixture session failed");
                await Task.Delay(20, ct);
            }
        }

        window.Loaded += async (_, _) =>
        {
            try
            {
                await Until(() => window.collection is not null);
                var options = new ViewerPreferences { FullScreen = false, Gpu = false, Network = 1 };
                var first = await StartHost("Session A", options);
                var second = await StartHost("Session B", options with { FramesPerSecond = 60, VideoMaximumHeight = 720 });
                string secondPin = PasswordLoginSettings.ReadServerPin(second.TrustKey)!;
                second = second with
                {
                    Relay = new(new(new Uri("https://127.0.0.1:1/"), Guid.NewGuid()), "123456789", secondPin),
                    Endpoint = null,
                    AdditionalEndpoints = [new("127.0.0.1", 1)],
                    PathPreference = ConnectionPathPreference.SpecifiedDirect,
                    RequiredDirectEndpoint = second.Endpoint,
                    VerifiedHostFingerprint = secondPin
                };
                await window.Write(() => window.library.Save(first, "", false));
                await window.Write(() => window.library.Save(second, "", false));
                await window.Write(() => window.library.Change(value => value with { SaveThumbnails = true }));
                var firstRun = window.Connect(first.Id, password);
                await window.Connect(first.Id, password);
                await Until(() => window.sessions.Phase(first.Id) == ConnectionPhase.Connected &&
                    window.cards[first.Id].Thumbnail is not null);
                var secondRun = window.Connect(second.Id, password);
                await Until(() => window.sessions.Phase(second.Id) == ConnectionPhase.Connected &&
                    window.cards[second.Id].Thumbnail is not null &&
                    window.collection!.Entries.All(device => device.LastConnectedAt is not null));
                var visibleSessions = app.Windows.OfType<ViewerWindow>().Where(view => view.IsVisible).ToArray();
                if (!window.IsVisible || visibleSessions.Length != 2 || visibleSessions.Any(view =>
                    (view.FindName("image") as Image)?.Source is null) ||
                    window.collection!.Entries.Any(device => device.LastConnectedAt is null))
                    throw new IOException("Two independent windows with authorized frames and successful history were expected");
                if (window.collection!.Entries.Any(device =>
                    !DeviceDirectoryProtocol.IsHash(device.VerifiedHostFingerprint) ||
                    device.VerifiedHostFingerprint != PasswordLoginSettings.ReadServerPin(hosts.Single(host => host.Device.Id == device.Id).Device.TrustKey)))
                    throw new IOException("The managed device did not retain the approved session certificate fingerprint");
                window.sessions.Close(first.Id);
                await firstRun.WaitAsync(ct);
                if (window.sessions.Phase(first.Id) != ConnectionPhase.Idle || window.sessions.Phase(second.Id) != ConnectionPhase.Connected)
                    throw new IOException("Disconnect affected a neighboring session");
                window.sessions.Close(second.Id);
                await secondRun.WaitAsync(ct);
                await window.Write(() => window.library.Delete(first.Id));
                await window.thumbnails.Delete(first.Id);
                if (window.thumbnails.Load(first.Id) is not null || window.thumbnails.Load(second.Id) is null)
                    throw new IOException("Deleting one device did not isolate thumbnail cleanup");
                await window.ClearThumbnails();
                if (window.thumbnails.Load(second.Id) is not null)
                    throw new IOException("Cleared thumbnail was retained");
                Console.WriteLine("PASS managed Viewer password/TLS and Host approval: two independent sessions, pinned direct connection with an unreachable directory, history and thumbnail cleanup, and isolated disconnect");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                await window.sessions.CloseAll();
                foreach (var fixture in hosts)
                {
                    if (fixture.Process.HasExited) continue;
                    await fixture.Process.StandardInput.WriteLineAsync("STOP");
                    await fixture.Process.StandardInput.FlushAsync();
                }
                window.Close();
            }
        };

        try
        {
            app.Run(window);
            foreach (var fixture in hosts)
            {
                fixture.Process.WaitForExitAsync(ct).GetAwaiter().GetResult();
                fixture.Events.GetAwaiter().GetResult();
                if (fixture.Process.ExitCode != 0) throw new IOException(fixture.Process.StandardError.ReadToEnd());
            }
        }
        finally
        {
            foreach (var fixture in hosts)
            {
                if (!fixture.Process.HasExited) fixture.Process.Kill(entireProcessTree: true);
                fixture.Process.Dispose();
                PasswordLoginSettings.SaveServerPin(fixture.Device.TrustKey, null);
            }
        }
    }
}
