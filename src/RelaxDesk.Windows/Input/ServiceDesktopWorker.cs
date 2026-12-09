using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

public static class ServiceDesktopWorker
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint { public int X,Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetPhysicalCursorPos")]
    private static extern bool GetCursorPos(out CursorPoint point);
    internal static ServiceInputDesktop AuthorizedDesktop(WindowsSessionSnapshot snapshot, uint? lockedConsoleSession)
    {
        if (lockedConsoleSession is not null && snapshot.SessionId == lockedConsoleSession &&
            snapshot.IsActiveLockedConsole && snapshot.AllowSecureDesktop &&
            snapshot.ThreadDesktop is "Default" or "Winlogon" && snapshot.InputDesktop == "Winlogon")
            return ServiceInputDesktop.LockedConsole;

        snapshot.EnsureAllowed();
        if (snapshot.InputDesktop != "Winlogon") return ServiceInputDesktop.UserDesktop;
        if (snapshot.Locked != false)
            throw new WindowsSessionUnavailableException("secure-desktop-lock-state-unverified");
        return ServiceInputDesktop.UacConsent;
    }

    internal static void EnsureCaptureAllowed(WindowsSessionSnapshot snapshot)
        => _ = AuthorizedDesktop(snapshot, null);

    internal static bool ConsentCaptureEnded(WindowsSessionSnapshot snapshot, Func<bool> consentIsForeground)
    {
        if (snapshot.Denial == "input-desktop-unavailable") return true;
        EnsureCaptureAllowed(snapshot);
        return snapshot.InputDesktop != "Winlogon" || !consentIsForeground();
    }

    // Both channels have already authenticated the coordinator's SID/PID/session.
    // Input and GDI capture share one dedicated OS thread, never a UI/CLR pool thread.
    // A locked-console scope must come from broker authorization, never a Viewer message.
    public static async Task Run(Stream inputChannel, Stream desktopChannel, Guid grant,
        Func<WindowsDisplaySelection> display, CancellationToken cancellation, Action<string>? diagnostic=null,
        uint? lockedConsoleSession = null, bool reportConsolePrimary = false)
    {
        WindowsInputPrivilege.EnsureSystemInputProcess();
        var original = WindowsSessionAccess.Read();
        _ = AuthorizedDesktop(original, lockedConsoleSession);
        if (lockedConsoleSession is not null &&
            (original.SessionId != lockedConsoleSession || original.ConsoleSessionId != lockedConsoleSession))
            throw new WindowsSessionUnavailableException("physical-console-session-changed");
        using var thread = new InputDesktopThread();
        WindowsDisplaySelection selection = null!;
        string? consolePrimaryIdentity = null;
        WindowsInputSession? input = null;
        var state = new ServiceDesktopEpoch();
        ServiceSecureCapture? secureCapture=null;
        string? lastInputGate=null;
        void InputGate(string value)
        {
            if(lastInputGate==value)return;
            lastInputGate=value;diagnostic?.Invoke($"service_input_gate={value} desktop_epoch={state.Epoch}");
        }
        thread.Invoke(() =>
        {
            if (reportConsolePrimary)
            {
                if (lockedConsoleSession is null || EnsureSnapshotAllowed(WindowsSessionAccess.Read()) != ServiceInputDesktop.LockedConsole)
                    throw new WindowsSessionUnavailableException("locked-console-output-required");
                WindowsDesktopSwitch.SyncThreadToInputDesktop();
                var attached = WindowsSessionAccess.Read();
                if (EnsureSnapshotAllowed(attached) != ServiceInputDesktop.LockedConsole || attached.InputDesktop != attached.ThreadDesktop)
                    throw new InputDesktopChangedException();
            }
            selection = display();
            if (reportConsolePrimary)
            {
                var topology = ServiceDesktopProtocol.ValidateConsolePrimary(new(selection.Topology, [selection.Device], selection.Device, 1));
                consolePrimaryIdentity = DisplayTopologyAuthorization.Target(topology, topology.Selected);
            }
            input = new WindowsInputSession(() => selection);
            Observe();
        });
        (WindowsSessionSnapshot Snapshot, ServiceInputDesktop Desktop) Observe()
        {
            var before=WindowsSessionAccess.Read();
            EnsureSnapshotAllowed(before);
            if(before.InputDesktop!=before.ThreadDesktop){secureCapture?.Dispose();secureCapture=null;}
            WindowsDesktopSwitch.SyncThreadToInputDesktop();
            var snapshot = WindowsSessionAccess.Read();
            var desktop = EnsureSnapshotAllowed(snapshot);
            if (snapshot.InputDesktop != snapshot.ThreadDesktop)
                throw new InputDesktopChangedException();
            if (state.Observe(desktop))
            { secureCapture?.Dispose();secureCapture=null;input!.ReleaseAll(); }
            return (snapshot, desktop);
        }
        ServiceInputDesktop EnsureSnapshotAllowed(WindowsSessionSnapshot snapshot)
        {
            if (snapshot.SessionChangeFrom(original) is { } change)
                throw new WindowsSessionUnavailableException(change);
            return AuthorizedDesktop(snapshot, lockedConsoleSession);
        }
        void BeginTransition()
        {
            state.BeginTransition();
            secureCapture?.Dispose();
            secureCapture = null;
        }
        bool IsTransition(Exception error) => error is InputDesktopChangedException ||
            error is WindowsSessionUnavailableException { Reason: "input-desktop-unavailable" } ||
            reportConsolePrimary && error is DisplayMetadataUnavailableException;

        void OnDesktop(Action operation) => thread.Invoke(() =>
        {
            try { operation(); }
            catch (IOException error) when (IsTransition(error)) { BeginTransition(); }
        });
        void Release() => OnDesktop(() => { Observe(); input!.ReleaseAll(); });
        void Select(string device, bool refreshDefaultGeometry = false)
        {
            bool sameDevice = selection.Device == device;
            if (sameDevice && (!refreshDefaultGeometry || consolePrimaryIdentity is null)) return;
            if (consolePrimaryIdentity is not null)
            {
                if (!refreshDefaultGeometry)
                    throw new InvalidDataException("The locked desktop output binding cannot change");
                var current = WindowsDisplays.Enumerate(false, true);
                var matches = current.Where(output => output.Identity == consolePrimaryIdentity).Take(2).ToArray();
                // The Host can still be polling the old display name while it
                // waits for Default; it must never receive secure pixels here.
                if (refreshDefaultGeometry && sameDevice && (matches.Length != 1 || matches[0].Id != device))
                    return;
                if (matches.Length != 1 || matches[0].Id != device)
                    throw new InvalidDataException("Requested output is outside the locked console primary grant");
                if (sameDevice && DisplayTopologyAuthorization.Same(current, selection.Topology)) return;
                var next = new WindowsDisplaySelection(current, device);
                next.EnsureCurrent();
                input!.ReleaseAll();
                BeginTransition();
                selection = next;
                return;
            }
            input!.ReleaseAll();secureCapture?.Dispose();secureCapture=null;
            selection = selection.Select(device);
            selection.EnsureCurrent();
        }
        void Inject(RemoteInput command, long epoch) => thread.Invoke(() =>
        {
            WindowsSessionSnapshot snapshot;
            ServiceInputDesktop desktop;
            try { (snapshot, desktop) = Observe(); }
            catch (IOException error) when (IsTransition(error))
            { BeginTransition(); return; }
            if (desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground()) {InputGate("consent-not-foreground");return;}
            if (!state.Accept(epoch)) {InputGate("stale-epoch");return;} // Never replay an event from the old visible desktop.
            WindowsDesktopSwitch.ExpectedInputDesktop = snapshot.InputDesktop;
            WindowsDesktopSwitch.ExpectedInputAuthorization = () =>
            {
                var current = WindowsSessionAccess.Read();
                var currentDesktop = EnsureSnapshotAllowed(current);
                if (currentDesktop != desktop || currentDesktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground())
                    throw new InputDesktopChangedException();
            };
            try { InputGate(input!.TryInject(command)?"accepted":$"temporarily-blocked win32={input.LastRejectedWin32Error}"); }
            catch (IOException error) when (IsTransition(error)) { BeginTransition(); }
            finally { WindowsDesktopSwitch.ExpectedInputDesktop = null; WindowsDesktopSwitch.ExpectedInputAuthorization = null; }
        });
        ServiceDesktopFrame Capture(long sequence, string device)
        {
            ServiceDesktopFrame? frame = null;
            thread.Invoke(() =>
            {
                var (snapshot, desktop) = Observe();
                Select(device, refreshDefaultGeometry: desktop == ServiceInputDesktop.UserDesktop);
                if (desktop == ServiceInputDesktop.UserDesktop) state.Observe(desktop);
                if (!state.Secure) { frame = new(sequence, state.Epoch, ServiceDesktopKind.Default, 0, 0, []); return; }
                if (desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground()) { frame = new(sequence,state.Epoch,ServiceDesktopKind.Transition,0,0,[]); return; }
                long epoch = state.Epoch;
                secureCapture??=new ServiceSecureCapture(selection,diagnostic);
                byte[]? pixels = null;
                try
                {
                    if (reportConsolePrimary) selection.EnsureCurrent();
                    pixels = secureCapture.Capture();
                    if (reportConsolePrimary) selection.EnsureCurrent();
                    if (!GetCursorPos(out var pointer))
                        throw new IOException("Secure desktop cursor position unavailable");
                    var (after, afterDesktop) = Observe();
                    if (after.InputDesktop != snapshot.InputDesktop || afterDesktop != desktop || state.Epoch != epoch ||
                        desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground())
                        throw new InputDesktopChangedException();

                    frame = new(sequence, epoch, ServiceDesktopKind.Secure, selection.Bounds.Width,
                        selection.Bounds.Height, pixels, pointer.X, pointer.Y);
                    pixels = null; // The capture loop now owns this buffer.
                }
                catch (SecureFramePendingException)
                {
                    frame = new(sequence, state.Epoch, ServiceDesktopKind.Transition, 0, 0, []);
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.ExternalException)
                {
                    var current = WindowsSessionAccess.Read();
                    if (current.SessionChangeFrom(original) is { } change)
                        throw new WindowsSessionUnavailableException(change);
                    if (!IsTransition(error) && current.InputDesktop is not null &&
                        EnsureSnapshotAllowed(current) == desktop &&
                        (desktop != ServiceInputDesktop.UacConsent || WindowsUacDesktop.ConsentIsForeground()))
                        throw;
                    BeginTransition();
                    diagnostic?.Invoke($"secure_capture_interrupted desktop_epoch={state.Epoch} error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    frame = new(sequence, state.Epoch, ServiceDesktopKind.Transition, 0, 0, []);
                }
                finally
                {
                    if (pixels is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(pixels);
                }
            });
            return frame!;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                ready.CancelAfter(TimeSpan.FromSeconds(2));
                await Wire.Write(inputChannel, new(AdminInputChannel.Ready, Origin: grant.ToString("N")), ready.Token);
                var desktopReady = reportConsolePrimary
                    ? new Packet(ServiceDesktopProtocol.ConsoleTopologyReady, Origin: grant.ToString("N"),
                        DisplayState: ServiceDesktopProtocol.ValidateConsolePrimary(new(selection.Topology, [selection.Device], selection.Device, 1)))
                    : new Packet(ServiceDesktopProtocol.Ready, Origin: grant.ToString("N"));
                await Wire.Write(desktopChannel, desktopReady, ready.Token);
            }
            Task commands = AdminInputChannel.Run(inputChannel, grant,
                _ => throw new InvalidDataException("Service input requires a desktop epoch"), Release, lifetime.Token,
                device => OnDesktop(() => { var (_, desktop) = Observe(); Select(device, desktop == ServiceInputDesktop.UserDesktop); }), Inject);
            Task capture = CaptureLoop();
            long unavailableSince = 0;
            Task watch = WindowsSessionAccess.Watch(lifetime.Token, authorize: snapshot =>
            {
                if (snapshot.Denial == "input-desktop-unavailable")
                {
                    unavailableSince = unavailableSince == 0 ? Environment.TickCount64 : unavailableSince;
                    if (Environment.TickCount64 - unavailableSince < 2000) return;
                }
                else unavailableSince = 0;
                _ = EnsureSnapshotAllowed(snapshot);
            });
            Task first = await Task.WhenAny(commands, capture, watch);
            try { await first; }
            finally
            {
                await lifetime.CancelAsync();
                desktopChannel.Dispose(); inputChannel.Dispose();
                foreach (Task task in new[] { commands, capture, watch })
                    if (task != first) try { await task; } catch (Exception) { }
            }
        }
        finally { thread.Invoke(() => {secureCapture?.Dispose();input!.Dispose();}); }

        async Task CaptureLoop()
        {
            long sequence = 0;
            long nextMetadataDiagnostic = 0;
            while (true)
            {
                var request = await Wire.Read(desktopChannel, lifetime.Token, 2048);
                if (!AdminInputChannel.ValidDisplay(request.Text) || sequence == long.MaxValue ||
                    request != new Packet(ServiceDesktopProtocol.Request, sequence + 1, Text: request.Text, Origin: grant.ToString("N")))
                    throw new InvalidDataException("Invalid secure desktop capture binding or sequence");
                ServiceDesktopFrame frame;
                try { frame = Capture(++sequence, request.Text!); }
                catch (IOException error) when (IsTransition(error))
                {
                    long epoch = 0;
                    thread.Invoke(() => { BeginTransition(); epoch = state.Epoch; });
                    long now = Environment.TickCount64;
                    if (error is DisplayMetadataUnavailableException && now >= nextMetadataDiagnostic)
                    {
                        nextMetadataDiagnostic = now + 1000;
                        diagnostic?.Invoke($"console_display_metadata_unavailable desktop_epoch={epoch} hresult=0x{error.HResult:X8}");
                    }
                    frame = new(sequence, epoch, ServiceDesktopKind.Transition, 0, 0, []);
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try { await ServiceDesktopProtocol.Write(desktopChannel, frame, deadline.Token); }
                finally { if(frame.Pixels.Length != 0) System.Security.Cryptography.CryptographicOperations.ZeroMemory(frame.Pixels); }
            }
        }
    }
}
