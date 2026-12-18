using RelaxDesk.SharedUI;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Display;
using RelaxDesk.HostShell.Hosting;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private Process? _virtualDisplayGuard;
    private NamedPipeServerStream? _virtualDisplayPipe;
    private StreamReader? _virtualDisplayReader;
    private StreamWriter? _virtualDisplayWriter;
    private Task<string>? _virtualDisplayEvents;
    private DisplayTopologyLease? _virtualDisplayFallback;
    private string? _virtualSharingDisplay, _virtualSharingIdentity;
    private bool _openingVirtualDisplay, _privateDisplayPending;

    private void ConfigureVirtualDisplaySharing()
    {
        StartVirtualDisplay.Click += async (_, _) => await StartVirtualDisplaySharing(privacy: false);
        StartPrivateDisplay.Click += async (_, _) => await StartVirtualDisplaySharing(privacy: true);
    }

    private void UpdateVirtualDisplaySharing()
    {
        bool available = start.IsEnabled && !Host.Running && !RestartPending && !_openingVirtualDisplay &&
            _virtualDisplayGuard is null && !ServiceRequired;
        StartVirtualDisplay.IsEnabled = StartPrivateDisplay.IsEnabled = available;
    }

    private async Task StartVirtualDisplaySharing(bool privacy)
    {
        if (_openingVirtualDisplay || _virtualDisplayGuard is not null || Host.Running || RestartPending ||
            _closing || ServiceRequired || !start.IsEnabled) return;
        string title = Strings.Get(privacy ? "Host.StartPrivateDisplay" : "Host.StartVirtualDisplay");
        if (!FluentDialog.Confirm(this, Strings.Get(privacy ? "Host.PrivateDisplayConfirm" : "Host.VirtualDisplayConfirm"), title,
                confirmText: Strings.Get("Admission.Continue"), cancelText: Strings.Get("Common.Cancel"),
                tone: FluentDialogTone.Warning)) return;
        if (Host.Running || _closing || !VirtualDisplayGuard.IsUnlockedConsole()) return;

        _openingVirtualDisplay = true;
        UpdateServiceControls();
        try
        {
            _virtualDisplayFallback = new DisplayTopologyLease();
            string pipeName = VirtualDisplayGuard.PipePrefix + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _virtualDisplayPipe = pipe;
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
            _virtualDisplayGuard = guard;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await pipe.WaitForConnectionAsync(deadline.Token);
            if (!VirtualDisplayGuard.IsExpectedClient(pipe, (uint)guard.Id))
                throw new IOException("The elevated virtual display process could not be authenticated.");
            var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            _virtualDisplayReader = reader;
            _virtualDisplayWriter = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            string? ready = await reader.ReadLineAsync(deadline.Token);
            if (ready?.StartsWith("ERROR ", StringComparison.Ordinal) == true)
                throw new IOException(ready["ERROR ".Length..]);
            const string prefix = @"\\.\DISPLAY";
            if (ready?.Split(' ') is not ["READY", var display, var identity] || !display.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                display.Length == prefix.Length || !display[prefix.Length..].All(char.IsAsciiDigit) ||
                identity.Length != 64 || !identity.All(char.IsAsciiHexDigit) || guard.HasExited || _closing)
                throw new IOException(Strings.Get("Host.VirtualDisplayTimeout"));
            _virtualSharingDisplay = display;
            _virtualSharingIdentity = identity;
            _privateDisplayPending = privacy;
            _virtualDisplayEvents = reader.ReadToEndAsync();
            _ = ObserveVirtualDisplayGuard(guard);
            await StartSharing();
            if (!Host.Running) await EndVirtualDisplay();
        }
        catch (Exception error)
        {
            await EndVirtualDisplay();
            if (!_closing)
                detail.Text = error is OperationCanceledException ? Strings.Get("Host.VirtualDisplayTimeout") : error.Message;
        }
        finally
        {
            _openingVirtualDisplay = false;
            UpdateServiceControls();
        }
    }

    private async Task ActivatePrivateDisplay()
    {
        if (!_privateDisplayPending || _virtualDisplayWriter is not { } writer) return;
        _privateDisplayPending = false;
        try { await writer.WriteLineAsync("PRIVATE"); }
        catch (IOException) { await StopSharing(); }
        catch (InvalidOperationException) { await StopSharing(); }
    }

    private async Task ObserveVirtualDisplayGuard(Process guard)
    {
        try { await guard.WaitForExitAsync(); }
        catch (InvalidOperationException) { return; }
        if (ReferenceEquals(_virtualDisplayGuard, guard)) await StopSharing();
    }

    private async Task EndVirtualDisplay()
    {
        var guard = _virtualDisplayGuard;
        var pipe = _virtualDisplayPipe;
        var reader = _virtualDisplayReader;
        var writer = _virtualDisplayWriter;
        var events = _virtualDisplayEvents;
        var fallback = _virtualDisplayFallback;
        _virtualDisplayGuard = null;
        _virtualDisplayPipe = null;
        _virtualDisplayReader = null;
        _virtualDisplayWriter = null;
        _virtualDisplayEvents = null;
        _virtualDisplayFallback = null;
        _virtualSharingDisplay = null;
        _virtualSharingIdentity = null;
        _privateDisplayPending = false;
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
                            LocalizedText.Bind<TextBlock>(detail, "Text", "Host.VirtualDisplayRestorePending");
                    }
                    catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        Host.RecordLifecycle("virtual_display_fallback_failed " + error.GetType().Name);
                        LocalizedText.Bind<TextBlock>(detail, "Text", "Host.VirtualDisplayRestorePending");
                    }
                }
                if (events is not null && (await events).Trim() is { Length: > 0 } reason)
                    detail.Text = reason.StartsWith("ERROR ", StringComparison.Ordinal) ? reason["ERROR ".Length..] : reason;
            }
        }
        catch (OperationCanceledException)
        {
            // Closing the pipe signals the recovery process even after timeout.
            LocalizedText.Bind<TextBlock>(detail, "Text", "Host.VirtualDisplayRestorePending");
        }
        catch (IOException)
        {
            LocalizedText.Bind<TextBlock>(detail, "Text", "Host.VirtualDisplayRestorePending");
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
