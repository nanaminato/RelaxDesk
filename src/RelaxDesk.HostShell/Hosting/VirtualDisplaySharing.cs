using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Windows;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    Process? virtualDisplayGuard;
    NamedPipeServerStream? virtualDisplayPipe;
    StreamReader? virtualDisplayReader;
    StreamWriter? virtualDisplayWriter;
    Task<string>? virtualDisplayEvents;
    DisplayTopologyLease? virtualDisplayFallback;
    string? virtualSharingDisplay, virtualSharingIdentity;
    bool openingVirtualDisplay, privateDisplayPending;

    void ConfigureVirtualDisplaySharing()
    {
        StartVirtualDisplay.Click += async (_, _) => await StartVirtualDisplaySharing(privacy: false);
        StartPrivateDisplay.Click += async (_, _) => await StartVirtualDisplaySharing(privacy: true);
    }

    void UpdateVirtualDisplaySharing()
    {
        bool available = start.IsEnabled && !Host.Running && !RestartPending && !openingVirtualDisplay &&
            virtualDisplayGuard is null && !ServiceRequired;
        StartVirtualDisplay.IsEnabled = StartPrivateDisplay.IsEnabled = available;
    }

    async Task StartVirtualDisplaySharing(bool privacy)
    {
        if (openingVirtualDisplay || virtualDisplayGuard is not null || Host.Running || RestartPending ||
            closing || ServiceRequired || !start.IsEnabled) return;
        string title = Strings.Get(privacy ? "Host.StartPrivateDisplay" : "Host.StartVirtualDisplay");
        if (MessageBox.Show(this, Strings.Get(privacy ? "Host.PrivateDisplayConfirm" : "Host.VirtualDisplayConfirm"), title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Host.Running || closing || !VirtualDisplayGuard.IsUnlockedConsole()) return;

        openingVirtualDisplay = true;
        UpdateServiceControls();
        try
        {
            virtualDisplayFallback = new DisplayTopologyLease();
            string pipeName = VirtualDisplayGuard.PipePrefix + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            virtualDisplayPipe = pipe;
            var launch = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("Host executable unavailable."))
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            };
            if (Path.GetFileNameWithoutExtension(launch.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                launch.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            launch.ArgumentList.Add("--virtual-display-guard");
            launch.ArgumentList.Add(privacy ? "private" : "extended");
            launch.ArgumentList.Add(pipeName);
            launch.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var guard = Process.Start(launch) ?? throw new IOException("Virtual display recovery process could not start.");
            virtualDisplayGuard = guard;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await pipe.WaitForConnectionAsync(deadline.Token);
            if (!VirtualDisplayGuard.IsExpectedClient(pipe, (uint)guard.Id))
                throw new IOException("The elevated virtual display process could not be authenticated.");
            var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            virtualDisplayReader = reader;
            virtualDisplayWriter = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            string? ready = await reader.ReadLineAsync(deadline.Token);
            if (ready?.StartsWith("ERROR ", StringComparison.Ordinal) == true)
                throw new IOException(ready["ERROR ".Length..]);
            const string prefix = @"\\.\DISPLAY";
            if (ready?.Split(' ') is not ["READY", var display, var identity] || !display.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                display.Length == prefix.Length || !display[prefix.Length..].All(char.IsAsciiDigit) ||
                identity.Length != 64 || !identity.All(char.IsAsciiHexDigit) || guard.HasExited || closing)
                throw new IOException(Strings.Get("Host.VirtualDisplayTimeout"));
            virtualSharingDisplay = display;
            virtualSharingIdentity = identity;
            privateDisplayPending = privacy;
            virtualDisplayEvents = reader.ReadToEndAsync();
            _ = ObserveVirtualDisplayGuard(guard);
            await StartSharing();
            if (!Host.Running) await EndVirtualDisplay();
        }
        catch (Exception error)
        {
            await EndVirtualDisplay();
            if (!closing)
                detail.Text = error is OperationCanceledException ? Strings.Get("Host.VirtualDisplayTimeout") : error.Message;
        }
        finally
        {
            openingVirtualDisplay = false;
            UpdateServiceControls();
        }
    }

    async Task ActivatePrivateDisplay()
    {
        if (!privateDisplayPending || virtualDisplayWriter is not { } writer) return;
        privateDisplayPending = false;
        try { await writer.WriteLineAsync("PRIVATE"); }
        catch (IOException) { await StopSharing(); }
        catch (InvalidOperationException) { await StopSharing(); }
    }

    async Task ObserveVirtualDisplayGuard(Process guard)
    {
        try { await guard.WaitForExitAsync(); }
        catch (InvalidOperationException) { return; }
        if (ReferenceEquals(virtualDisplayGuard, guard)) await StopSharing();
    }

    async Task EndVirtualDisplay()
    {
        var guard = virtualDisplayGuard;
        var pipe = virtualDisplayPipe;
        var reader = virtualDisplayReader;
        var writer = virtualDisplayWriter;
        var events = virtualDisplayEvents;
        var fallback = virtualDisplayFallback;
        virtualDisplayGuard = null;
        virtualDisplayPipe = null;
        virtualDisplayReader = null;
        virtualDisplayWriter = null;
        virtualDisplayEvents = null;
        virtualDisplayFallback = null;
        virtualSharingDisplay = null;
        virtualSharingIdentity = null;
        privateDisplayPending = false;
        try
        {
            if (guard is null) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            if (writer is not null && !guard.HasExited)
            {
                try { await writer.WriteLineAsync("STOP".AsMemory(), deadline.Token); }
                catch (IOException) { pipe?.Dispose(); }
            }
            else pipe?.Dispose();
            await guard.WaitForExitAsync(deadline.Token);
            if (guard.ExitCode != 0)
            {
                // The shell still owns a copy if the guard itself crashed.
                if (fallback is not null && VirtualDisplayGuard.IsUnlockedConsole())
                {
                    try
                    {
                        if (!await Task.Run(() => VirtualDisplayGuard.RestoreAfterGuardLoss(fallback)))
                            LocalizedText.Bind(detail, "Text", "Host.VirtualDisplayRestorePending");
                    }
                    catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        Host.RecordLifecycle("virtual_display_fallback_failed " + error.GetType().Name);
                        LocalizedText.Bind(detail, "Text", "Host.VirtualDisplayRestorePending");
                    }
                }
                if (events is not null && (await events).Trim() is { Length: > 0 } reason)
                    detail.Text = reason.StartsWith("ERROR ", StringComparison.Ordinal) ? reason["ERROR ".Length..] : reason;
            }
        }
        catch (OperationCanceledException)
        {
            // Closing the pipe signals the recovery process even after timeout.
            LocalizedText.Bind(detail, "Text", "Host.VirtualDisplayRestorePending");
        }
        catch (IOException)
        {
            LocalizedText.Bind(detail, "Text", "Host.VirtualDisplayRestorePending");
        }
        finally
        {
            pipe?.Dispose();
            reader?.Dispose();
            try { writer?.Dispose(); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            guard?.Dispose();
        }
    }
}
