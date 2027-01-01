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

    internal static ServiceInputDesktop SignInDesktop(WindowsSessionSnapshot snapshot, uint? session, Func<bool> authorized)
    {
        if (session is > 0 and < uint.MaxValue && snapshot.SessionId == session && snapshot.ConsoleSessionId == session &&
            snapshot.ConnectionState is 0 or 1 && snapshot.VisibleWindowStation == true && snapshot.AllowSecureDesktop &&
            snapshot.ThreadDesktop is "Default" or "Winlogon" && snapshot.InputDesktop == "Winlogon" && authorized())
            return ServiceInputDesktop.LockedConsole;
        throw new WindowsSessionUnavailableException("sign-in-desktop-ended");
    }

    // The ordinary capture guard rightly rejects a locked desktop. Issue this
    // narrower guard only from an authenticated worker, tied to its capture thread.
    internal sealed class SecureCaptureScope(Func<WindowsSessionSnapshot, ServiceInputDesktop> authorize,
        ServiceInputDesktop expected)
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        internal void Ensure() => Ensure(WindowsSessionAccess.Read(), WindowsUacDesktop.ConsentIsForeground);

        internal void Ensure(WindowsSessionSnapshot snapshot, Func<bool> consent)
        {
            if (_thread != Environment.CurrentManagedThreadId || !snapshot.AllowSecureDesktop ||
                snapshot.ThreadDesktop != "Winlogon" || snapshot.InputDesktop != "Winlogon" ||
                expected is not (ServiceInputDesktop.LockedConsole or ServiceInputDesktop.UacConsent) ||
                authorize(snapshot) != expected || expected == ServiceInputDesktop.UacConsent && !consent())
                throw new InputDesktopChangedException();
        }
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
    // Input and secure capture each own a dedicated OS thread (never a UI/CLR pool thread),
    // so capture waits and pixel readback never block pointer/keyboard injection.
    // A locked-console scope must come from broker authorization, never a Viewer message.
    public static async Task Run(Stream inputChannel, Stream desktopChannel, Guid grant,
        Func<WindowsDisplaySelection> display, CancellationToken cancellation, Action<string>? diagnostic=null,
        uint? lockedConsoleSession = null, bool reportConsolePrimary = false, Func<bool>? signInAuthorized = null)
    {
        WindowsInputPrivilege.EnsureSystemInputProcess();
        var original = WindowsSessionAccess.Read();
        _ = EnsureSnapshotAllowed(original);
        if (lockedConsoleSession is not null &&
            (original.SessionId != lockedConsoleSession || original.ConsoleSessionId != lockedConsoleSession))
            throw new WindowsSessionUnavailableException("physical-console-session-changed");
        using var inputThread = new InputDesktopThread("RelaxDesk service input");
        using var captureThread = new InputDesktopThread("RelaxDesk service capture");
        object stateSync = new();
        WindowsDisplaySelection selection = null!;
        string? consolePrimaryIdentity = null;
        WindowsInputSession? input = null;
        var state = new ServiceDesktopEpoch();
        ServiceSecureCapture? secureCapture = null;
        long captureEpoch = 0;
        string? lastInputGate = null;
        void InputGate(string value)
        {
            if (lastInputGate == value) return;
            long currentEpoch;
            lock (stateSync) currentEpoch = state.Epoch;
            lastInputGate = value;
            diagnostic?.Invoke($"service_input_gate={value} desktop_epoch={currentEpoch}");
        }
        static void EnsureUacForeground()
        {
            if (!WindowsUacDesktop.ConsentIsForeground())
                throw new InputDesktopChangedException();
        }
        captureThread.Invoke(() =>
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
            var initial = display();
            if (reportConsolePrimary)
            {
                var topology = ServiceDesktopProtocol.ValidateConsolePrimary(new(initial.Topology, [initial.Device], initial.Device, 1));
                consolePrimaryIdentity = DisplayTopologyAuthorization.Target(topology, topology.Selected);
            }
            Volatile.Write(ref selection, initial);
            Observe(isCaptureThread: true);
        });
        inputThread.Invoke(() =>
        {
            input = new WindowsInputSession(() => Volatile.Read(ref selection), cachePointerGeometry: true, callerVerifiedDesktop: true);
            Observe(isCaptureThread: false);
        });
        (WindowsSessionSnapshot Snapshot, ServiceInputDesktop Desktop) Observe(bool isCaptureThread)
        {
            var snapshot = WindowsSessionAccess.Read();
            var desktop = EnsureSnapshotAllowed(snapshot);
            if (snapshot.InputDesktop != snapshot.ThreadDesktop)
            {
                if (isCaptureThread) { secureCapture?.Dispose(); secureCapture = null; }
                WindowsDesktopSwitch.SyncThreadToInputDesktop();
                snapshot = WindowsSessionAccess.Read();
                desktop = EnsureSnapshotAllowed(snapshot);
                if (snapshot.InputDesktop != snapshot.ThreadDesktop)
                    throw new InputDesktopChangedException();
            }
            bool changed;
            lock (stateSync) changed = state.Observe(desktop);
            if (changed)
            {
                if (isCaptureThread)
                {
                    secureCapture?.Dispose(); secureCapture = null;
                    inputThread.Post(() =>
                    {
                        try { input?.ReleaseAll(); }
                        catch (IOException) { }
                    });
                }
                else
                {
                    input?.ReleaseAll();
                }
            }
            return (snapshot, desktop);
        }
        ServiceInputDesktop EnsureSnapshotAllowed(WindowsSessionSnapshot snapshot)
        {
            if (snapshot.SessionChangeFrom(original) is { } change)
                throw new WindowsSessionUnavailableException(change);
            return signInAuthorized is null ? AuthorizedDesktop(snapshot, lockedConsoleSession)
                : SignInDesktop(snapshot, lockedConsoleSession, signInAuthorized);
        }
        void BeginTransition(bool isCaptureThread)
        {
            lock (stateSync) state.BeginTransition();
            if (isCaptureThread)
            {
                secureCapture?.Dispose();
                secureCapture = null;
            }
        }
        bool IsTransition(Exception error) => error is InputDesktopChangedException ||
            error is WindowsSessionUnavailableException { Reason: "input-desktop-unavailable" } ||
            reportConsolePrimary && error is DisplayMetadataUnavailableException;

        void OnInputDesktop(Action operation) => inputThread.Invoke(() =>
        {
            try { operation(); }
            catch (IOException error) when (IsTransition(error)) { BeginTransition(isCaptureThread: false); }
        });
        void Release() => OnInputDesktop(() => { Observe(isCaptureThread: false); input!.ReleaseAll(); });
        void Select(string device, bool isCaptureThread, bool refreshDefaultGeometry = false)
        {
            var currentSelection = Volatile.Read(ref selection);
            bool sameDevice = currentSelection.Device == device;
            if (sameDevice && !refreshDefaultGeometry) return;
            if (sameDevice && consolePrimaryIdentity is null)
            {
                // Only the ordered input channel signals a new approved layout.
                // Capture polls the device every frame, before Viewer acknowledgement.
                if (isCaptureThread) return;
                var refreshed = currentSelection.RefreshInputGeometry(WindowsDisplays.Enumerate(false, true));
                Volatile.Write(ref selection, refreshed);
                diagnostic?.Invoke($"service_input_geometry width={refreshed.Bounds.Width} height={refreshed.Bounds.Height}");
                return;
            }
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
                if (sameDevice && DisplayTopologyAuthorization.Same(current, currentSelection.Topology)) return;
                var next = new WindowsDisplaySelection(current, device);
                next.EnsureCurrent();
                if (isCaptureThread) inputThread.Post(() => { try { input?.ReleaseAll(); } catch (IOException) { } });
                else input?.ReleaseAll();
                BeginTransition(isCaptureThread);
                Volatile.Write(ref selection, next);
                return;
            }
            if (isCaptureThread)
            {
                secureCapture?.Dispose(); secureCapture = null;
                inputThread.Post(() => { try { input?.ReleaseAll(); } catch (IOException) { } });
            }
            else
            {
                input?.ReleaseAll();
            }
            var updated = currentSelection.Select(device);
            updated.EnsureCurrent();
            Volatile.Write(ref selection, updated);
        }
        void Inject(RemoteInput command, long epoch)
        {
            bool isMove = command.Kind == "move";
            inputThread.Post(() =>
            {
                WindowsSessionSnapshot snapshot;
                ServiceInputDesktop desktop;
                try { (snapshot, desktop) = Observe(isCaptureThread: false); }
                catch (IOException error) when (IsTransition(error))
                { BeginTransition(isCaptureThread: false); return; }
                if (desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground()) { InputGate("consent-not-foreground"); return; }
                bool accepted;
                lock (stateSync) accepted = state.Accept(epoch);
                if (!accepted) { InputGate("stale-epoch"); return; } // Never replay an event from the old visible desktop.
                WindowsDesktopSwitch.ExpectedInputDesktop = snapshot.InputDesktop;
                WindowsDesktopSwitch.ExpectedInputAuthorization = () =>
                {
                    lock (stateSync) if (!state.Accept(epoch)) throw new InputDesktopChangedException();
                    if (signInAuthorized is not null) EnsureSnapshotAllowed(WindowsSessionAccess.Read());
                    else if (desktop == ServiceInputDesktop.UacConsent) EnsureUacForeground();
                };
                try { InputGate(input!.TryInject(command) ? "accepted" : $"temporarily-blocked win32={input.LastRejectedWin32Error}"); }
                catch (DisplayTopologyChangedException) { InputGate("stale-geometry"); }
                catch (IOException error) when (IsTransition(error)) { BeginTransition(isCaptureThread: false); }
                finally { WindowsDesktopSwitch.ExpectedInputDesktop = null; WindowsDesktopSwitch.ExpectedInputAuthorization = null; }
            }, coalescable: isMove, coalesceKey: epoch);
        }
        ServiceDesktopFrame Capture(long sequence, string device, bool includePointer, bool allowUnchanged, out bool ownsPixels)
        {
            ServiceDesktopFrame? frame = null;
            bool owned = false;
            captureThread.Invoke(() =>
            {
                var (snapshot, desktop) = Observe(isCaptureThread: true);
                Select(device, isCaptureThread: true, refreshDefaultGeometry: desktop == ServiceInputDesktop.UserDesktop);
                long epoch;
                bool secure;
                lock (stateSync)
                {
                    if (desktop == ServiceInputDesktop.UserDesktop) state.Observe(desktop);
                    epoch = state.Epoch;
                    secure = state.Secure;
                }
                if (!secure) { frame = new(sequence, epoch, ServiceDesktopKind.Default, 0, 0, []); return; }
                if (desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground()) { frame = new(sequence, epoch, ServiceDesktopKind.Transition, 0, 0, []); return; }
                var activeSelection = Volatile.Read(ref selection);
                if (secureCapture is not null && captureEpoch != epoch)
                {
                    secureCapture.Dispose();
                    secureCapture = null;
                }
                if (secureCapture is null)
                {
                    secureCapture = new ServiceSecureCapture(activeSelection, diagnostic, new(EnsureSnapshotAllowed, desktop));
                    captureEpoch = epoch;
                }
                byte[]? pixels = null;
                try
                {
                    if (reportConsolePrimary) activeSelection.EnsureCurrent();
                    bool hasPixels = secureCapture.Capture(includePointer, allowUnchanged, out pixels);
                    if (reportConsolePrimary) activeSelection.EnsureCurrent();
                    if (!GetCursorPos(out var pointer))
                        throw new IOException("Secure desktop cursor position unavailable");
                    var (after, afterDesktop) = Observe(isCaptureThread: true);
                    long afterEpoch;
                    lock (stateSync) afterEpoch = state.Epoch;
                    if (after.InputDesktop != snapshot.InputDesktop || afterDesktop != desktop || afterEpoch != epoch ||
                        desktop == ServiceInputDesktop.UacConsent && !WindowsUacDesktop.ConsentIsForeground())
                        throw new InputDesktopChangedException();

                    if (!hasPixels)
                    {
                        frame = new(sequence, epoch, ServiceDesktopKind.Unchanged, 0, 0, [], pointer.X, pointer.Y);
                        return;
                    }
                    owned = secureCapture.OwnsBuffer(pixels!);
                    frame = new(sequence, epoch, ServiceDesktopKind.Secure, activeSelection.Bounds.Width,
                        activeSelection.Bounds.Height, pixels!, pointer.X, pointer.Y);
                    pixels = null; // Owned by ServiceSecureCapture (if reusable) or cleared after Write.
                }
                catch (SecureFramePendingException)
                {
                    long currentEpoch;
                    lock (stateSync) currentEpoch = state.Epoch;
                    frame = new(sequence, currentEpoch, ServiceDesktopKind.Transition, 0, 0, []);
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
                    BeginTransition(isCaptureThread: true);
                    long currentEpoch;
                    lock (stateSync) currentEpoch = state.Epoch;
                    diagnostic?.Invoke($"secure_capture_interrupted desktop_epoch={currentEpoch} error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    frame = new(sequence, currentEpoch, ServiceDesktopKind.Transition, 0, 0, []);
                }
                finally
                {
                    if (pixels is not null && (secureCapture is null || !secureCapture.OwnsBuffer(pixels)))
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(pixels);
                }
            });
            ownsPixels = owned;
            return frame!;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                ready.CancelAfter(TimeSpan.FromSeconds(2));
                await Wire.Write(inputChannel, new(AdminInputChannel.Ready, Origin: grant.ToString("N"),
                    Capabilities: [TextInjectionProtocol.Capability]), ready.Token);
                var currentSelection = Volatile.Read(ref selection);
                var desktopReady = reportConsolePrimary
                    ? new Packet(ServiceDesktopProtocol.ConsoleTopologyReady, Origin: grant.ToString("N"),
                        DisplayState: ServiceDesktopProtocol.ValidateConsolePrimary(new(currentSelection.Topology, [currentSelection.Device], currentSelection.Device, 1)),
                        PointerSync: true)
                    : new Packet(ServiceDesktopProtocol.Ready, Origin: grant.ToString("N"), PointerSync: true);
                await Wire.Write(desktopChannel, desktopReady, ready.Token);
            }
            Task commands = AdminInputChannel.Run(inputChannel, grant,
                _ => throw new InvalidDataException("Service input requires a desktop epoch"), Release, lifetime.Token,
                device => OnInputDesktop(() => { var (_, desktop) = Observe(isCaptureThread: false); Select(device, isCaptureThread: false, desktop == ServiceInputDesktop.UserDesktop); }), Inject);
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
        finally
        {
            captureThread.Invoke(() => { secureCapture?.Dispose(); secureCapture = null; });
            inputThread.Invoke(() => { input?.Dispose(); });
        }

        async Task CaptureLoop()
        {
            long sequence = 0;
            long nextMetadataDiagnostic = 0;
            while (true)
            {
                var request = await Wire.Read(desktopChannel, lifetime.Token, 2048);
                if (!AdminInputChannel.ValidDisplay(request.Text) || sequence == long.MaxValue ||
                    request.PointerSync is not (null or true) || request.SkipUnchanged is not (null or true) ||
                    request != new Packet(ServiceDesktopProtocol.Request, sequence + 1, Text: request.Text, Origin: grant.ToString("N"),
                        PointerSync: request.PointerSync, SkipUnchanged: request.SkipUnchanged))
                    throw new InvalidDataException("Invalid secure desktop capture binding or sequence");
                ServiceDesktopFrame frame;
                bool ownsPixels = false;
                try { frame = Capture(++sequence, request.Text!, includePointer: request.PointerSync != true, allowUnchanged: request.SkipUnchanged == true, out ownsPixels); }
                catch (IOException error) when (IsTransition(error))
                {
                    long epoch = 0;
                    captureThread.Invoke(() =>
                    {
                        BeginTransition(isCaptureThread: true);
                        lock (stateSync) epoch = state.Epoch;
                    });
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
                finally
                {
                    if (frame.Pixels.Length != 0 && !ownsPixels)
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(frame.Pixels);
                }
            }
        }
    }
}
