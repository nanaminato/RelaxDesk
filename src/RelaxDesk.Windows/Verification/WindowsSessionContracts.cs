using System.Diagnostics;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Verification;

public static class WindowsSessionContracts
{
    private sealed class PauseClock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    public static async Task Run()
    {
        int count=0;void Check(bool condition){if(!condition)throw new IOException($"Windows session contract {count+1} failed");count++;}
        var monitor = new DisplayInfo("fixture", new(0,0,640,480), 0,96,96,true,false,new string('A',64));
        int outputReads = 0;
        var restored = await WindowsDisplaySelection.WaitForConsoleOutput("fixture", TimeSpan.FromSeconds(2),
            () => ++outputReads switch
            {
                1 => [],
                2 => [monitor with { Id = "different" }],
                3 => [monitor with { Identity = null }],
                _ => [monitor]
            }, CancellationToken.None);
        Check(restored.Device == "fixture" && outputReads == 4);
        int renamedReads = 0;
        var renamed = await WindowsDisplaySelection.WaitForConsoleOutput("fixture", TimeSpan.FromSeconds(2),
            () => ++renamedReads switch
            {
                1 => [monitor with { Identity = new string('B',64) }],
                2 => [monitor, monitor with { Id = "ambiguous", Primary = false, Bounds = new(640,0,640,480) }],
                _ => [monitor with { Id = "renumbered" }]
            }, CancellationToken.None, monitor.Identity);
        Check(renamed.Device == "renumbered" && renamedReads == 3);
        try
        {
            await WindowsDisplaySelection.WaitForConsoleOutput(null, TimeSpan.FromMilliseconds(20),
                () => [], CancellationToken.None);
            throw new IOException("Missing console output was accepted");
        }
        catch (DisplayMetadataUnavailableException) { Check(true); }
        try
        {
            await WindowsDisplaySelection.WaitForConsoleOutput(null, TimeSpan.FromSeconds(2),
                () => throw new IOException("Cancelled request enumerated output"), new CancellationToken(true));
            throw new IOException("Cancelled display lookup was accepted");
        }
        catch (OperationCanceledException) { Check(true); }
        var active=new WindowsSessionSnapshot(1,0,true,"Default","Default");
        Check(active.Denial is null);active.EnsureAllowed();
        Check((active with { Locked = true }).Denial == "session-locked");
        Check((active with { InputDesktop = null }).Denial == "input-desktop-unavailable");
        Check((active with { InputDesktop = "Winlogon" }).Denial == "input-desktop-unsupported");
        var systemSecure = active with { ThreadDesktop = "Winlogon", InputDesktop = "Winlogon", AllowSecureDesktop = true };
        Check(systemSecure.Denial is null);
        systemSecure.EnsureAllowed();
        ServiceDesktopWorker.EnsureCaptureAllowed(systemSecure with { Locked = false }); Check(true);
        var consent = systemSecure with { Locked = false };
        var lockedConsole = systemSecure with { Locked = true, ConsoleSessionId = 1 };
        var curtain = active with { Locked = true, ConsoleSessionId = 1 };
        Check(WindowsLockScreen.CanDismiss(curtain, curtain, () => true, _ => 0));
        Check(!WindowsLockScreen.CanDismiss(curtain, curtain, () => false, _ => 0));
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x20, 0x5B })
            Check(!WindowsLockScreen.CanDismiss(curtain, curtain, () => true, k => k == key ? short.MinValue : (short)0));
        foreach (var denied in new[] { lockedConsole, curtain with { Locked = false }, curtain with { Locked = null },
            curtain with { SessionId = 2, ConsoleSessionId = 2 }, curtain with { ConsoleSessionId = 2 },
            curtain with { ConnectionState = 4 }, curtain with { AllowSecureDesktop = true },
            curtain with { InputDesktop = null }, curtain with { ThreadDesktop = "Other" } })
            Check(!WindowsLockScreen.CanDismiss(curtain, denied, () => throw new IOException("Unexpected foreground check"), _ => 0));
        var signIn = lockedConsole with { Locked = null, ConnectionState = 1 };
        var signInCapture = new ServiceDesktopWorker.SecureCaptureScope(
            snapshot => ServiceDesktopWorker.SignInDesktop(snapshot, 1, () => true), ServiceInputDesktop.LockedConsole);
        signInCapture.Ensure(signIn, () => false);
        Check(true);
        foreach (var changed in new[] { signIn with { InputDesktop = "Default" }, signIn with { ThreadDesktop = "Default" } })
        {
            try { signInCapture.Ensure(changed, () => true); throw new IOException("Lost secure binding"); }
            catch (InputDesktopChangedException) { Check(true); }
        }
        var uac = new ServiceDesktopWorker.SecureCaptureScope(snapshot => ServiceDesktopWorker.AuthorizedDesktop(snapshot, null),
            ServiceInputDesktop.UacConsent);
        try { uac.Ensure(consent, () => false); throw new IOException("Wrong consent foreground"); }
        catch (InputDesktopChangedException) { Check(true); }
        Check(ServiceDesktopWorker.SignInDesktop(signIn, 1, () => true) == ServiceInputDesktop.LockedConsole);
        foreach (var candidate in new[] { signIn with { InputDesktop = "Default" }, signIn with { ConsoleSessionId = 2 },
            signIn with { AllowSecureDesktop = false }, signIn with { ConnectionState = 4 }, signIn with { ThreadDesktop = "other" } })
        {
            try { ServiceDesktopWorker.SignInDesktop(candidate, 1, () => true); throw new IOException("Unexpected sign-in access"); }
            catch (WindowsSessionUnavailableException) { Check(true); }
        }
        try { ServiceDesktopWorker.SignInDesktop(signIn, 1, () => false); throw new IOException("Revoked sign-in accepted"); }
        catch (WindowsSessionUnavailableException) { Check(true); }
        Check(ServiceDesktopWorker.AuthorizedDesktop(lockedConsole, 1) == ServiceInputDesktop.LockedConsole);
        Check(ServiceDesktopWorker.AuthorizedDesktop(lockedConsole with { ThreadDesktop = "Default" }, 1) == ServiceInputDesktop.LockedConsole);
        Check(ServiceDesktopWorker.AuthorizedDesktop(consent, null) == ServiceInputDesktop.UacConsent);
        Check(ServiceDesktopWorker.AuthorizedDesktop(active, null) == ServiceInputDesktop.UserDesktop);
        foreach (var (snapshot, scope) in new (WindowsSessionSnapshot, uint?)[]
        {
            (lockedConsole, null),
            (lockedConsole, 2),
            (lockedConsole with { SessionId = 2 }, 1),
            (lockedConsole with { ConsoleSessionId = 2 }, 1),
            (lockedConsole with { ConnectionState = 4 }, 1),
            (lockedConsole with { Locked = null }, 1),
            (lockedConsole with { AllowSecureDesktop = false }, 1),
            (lockedConsole with { InputDesktop = "Default" }, 1),
            (lockedConsole with { ThreadDesktop = "Other" }, 1),
        })
        {
            try { _ = ServiceDesktopWorker.AuthorizedDesktop(snapshot, scope); throw new IOException("Invalid scope entered locked console"); }
            catch (WindowsSessionUnavailableException) { Check(true); }
        }
        Check(!ServiceDesktopWorker.ConsentCaptureEnded(consent, () => true));
        Check(ServiceDesktopWorker.ConsentCaptureEnded(consent, () => false));
        Check(ServiceDesktopWorker.ConsentCaptureEnded(consent with { InputDesktop = "Default" }, () => throw new InvalidOperationException()));
        Check(ServiceDesktopWorker.ConsentCaptureEnded(consent with { InputDesktop = null }, () => throw new InvalidOperationException()));
        foreach (bool? locked in new bool?[] { true, null })
        {
            try { ServiceDesktopWorker.EnsureCaptureAllowed(systemSecure with { Locked = locked }); throw new Exception("Unverified lock state allowed secure capture"); }
            catch (WindowsSessionUnavailableException) { Check(true); }
            try { ServiceDesktopWorker.ConsentCaptureEnded(consent with { Locked = locked }, () => false); throw new Exception("Locked or unverified secure desktop treated as a transition"); }
            catch (WindowsSessionUnavailableException) { Check(true); }
        }
        var autoPause = new DesktopElevationPause(new PauseClock());
        autoPause.CheckOrAutoPause(active);
        Check(!autoPause.IsPaused);
        autoPause.CheckOrAutoPause(active with { InputDesktop = null, InputDesktopOpenError = 5 });
        Check(autoPause.IsPaused);
        autoPause.CheckOrAutoPause(active with { InputDesktop = "Winlogon" });
        Check(autoPause.IsPaused);
        autoPause.CheckOrAutoPause(active);
        Check(!autoPause.IsPaused);
        var physical = active with { ConsoleSessionId = 1 };
        foreach (var secure in new[] { physical with { InputDesktop = null, InputDesktopOpenError = 5 },
                                      physical with { InputDesktop = "Winlogon" } })
        {
            secure.EnsureBrokerLeaseAllowedFrom(physical);
            Check(secure.TemporaryInputDesktopUnavailable && secure.Denial is not null);
        }
        foreach (var (snapshot, reason) in new[]
        {
            (physical with { InputDesktop = null, Locked = true }, "session-locked"),
            (physical with { InputDesktop = null, ConnectionState = 4 }, "session-not-active"),
            (physical with { InputDesktop = null, ConsoleSessionId = 2 }, "physical-console-session-changed"),
            (physical with { InputDesktop = null, SessionId = 2 }, "physical-console-session-changed")
        })
        {
            try { snapshot.EnsureBrokerLeaseAllowedFrom(physical); throw new IOException("Broker lease survived a session boundary"); }
            catch (WindowsSessionUnavailableException error) { Check(error.Reason == reason); }
        }
        foreach(var denied in new[]{active with{SessionId=null},active with{SessionId=0},active with{ConnectionState=null},active with{ConnectionState=4},active with{VisibleWindowStation=null},active with{VisibleWindowStation=false},active with{ThreadDesktop=null},active with{ThreadDesktop="Winlogon"},active with{InputDesktop=null},active with{InputDesktop="Winlogon"},active with{InputDesktop="default"}})
        {
            Check(denied.Denial is not null);
            try{denied.EnsureAllowed();throw new Exception("Session policy accepted unavailable state");}catch(WindowsSessionUnavailableException){Check(true);}
        }
        for(int state=1;state<10;state++)Check((active with{ConnectionState=state}).Denial=="session-not-active");
        var clock = new PauseClock();
        var pause = new DesktopElevationPause(clock);
        var parked = pause.Begin(active);
        Check(pause.IsPaused && !parked.IsCompleted);
        pause.Check(active with { InputDesktop = null });
        pause.Check(active with { InputDesktop = "Winlogon" });
        try { pause.Check(active with { Locked = true, InputDesktop = null }); throw new Exception("Pause masked a Windows lock"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "session-locked"); }
        try { pause.Check(active with { ConnectionState = 4 }); throw new Exception("Pause masked a WTS disconnect"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "session-not-active"); }
        try { pause.Check(active with { SessionId = 2 }); throw new Exception("Pause allowed a session switch"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "physical-console-session-changed"); }
        try { pause.Check(active with { SessionId = null }); throw new Exception("Pause masked a failed session query"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "session-query-failed"); }
        pause.CaptureParked();
        Check(parked.IsCompletedSuccessfully);
        try { pause.Resume(active with { InputDesktop = "Winlogon" }); throw new Exception("Pause resumed on secure desktop"); }
        catch (WindowsSessionUnavailableException) { Check(pause.IsPaused); }
        pause.Resume(active);
        Check(!pause.IsPaused);
        var returning = new DesktopElevationPause();
        _ = returning.Begin(active);
        returning.CaptureParked();
        int desktopReads = 0;
        using (var returnDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            await returning.ResumeWhenAvailable(() => ++desktopReads == 1 ? active with { InputDesktop = null } : active, returnDeadline.Token);
        }
        Check(desktopReads == 2 && !returning.IsPaused);
        _ = returning.Begin(active);
        returning.CaptureParked();
        using (var connectionClosed = new CancellationTokenSource())
        {
            try
            {
                await returning.ResumeWhenAvailable(() =>
                {
                    connectionClosed.Cancel();
                    return active;
                }, connectionClosed.Token);
                throw new IOException("A desktop returned after disconnect resumed capture");
            }
            catch (OperationCanceledException) when (connectionClosed.IsCancellationRequested) { Check(returning.IsPaused); }
        }
        foreach (var (snapshot, reason) in new[]
        {
            (active with { Locked = true }, "session-locked"),
            (active with { SessionId = 2 }, "physical-console-session-changed")
        })
        {
            try
            {
                await returning.ResumeWhenAvailable(() => snapshot, CancellationToken.None);
                throw new IOException("Unexpected desktop state resumed capture");
            }
            catch (WindowsSessionUnavailableException error) { Check(error.Reason == reason && returning.IsPaused); }
        }
        active = active with { ConsoleSessionId = 1 };
        Check((active with { ConsoleSessionId = 2, ConnectionState = 4 }).SessionChangeFrom(active) == "physical-console-session-changed");
        Check((active with { Locked = true }).SessionChangeFrom(active) is null);
        Check((active with { SessionId = null }).SessionChangeFrom(active) == "session-query-failed");
        _ = pause.Begin(active);
        try { pause.Check(active with { ConsoleSessionId = uint.MaxValue }); throw new Exception("Pause allowed a detached console"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "physical-console-session-changed"); }
        clock.Ticks = TimeSpan.FromSeconds(61).Ticks;
        try { pause.Check(active with { InputDesktop = null }); throw new Exception("Pause was not bounded"); }
        catch (WindowsSessionUnavailableException error) { Check(error.Reason == "expected-desktop-transition-expired"); }
        int reads=0;using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try{await WindowsSessionAccess.Watch(deadline.Token,()=>++reads<3?active:active with{InputDesktop="Winlogon"},TimeSpan.FromMilliseconds(1));throw new Exception("Watch failed to stop");}
        catch(WindowsSessionUnavailableException){Check(reads==3);}
        reads = 0;
        foreach (uint replacement in new[] { 2u, uint.MaxValue })
        {
            reads = 0;
            try
            {
                await WindowsSessionAccess.Watch(deadline.Token,
                    () => active with { ConsoleSessionId = ++reads == 1 ? 1u : replacement }, TimeSpan.FromMilliseconds(1));
                throw new IOException("Watch accepted a detached physical console");
            }
            catch (WindowsSessionUnavailableException error) { Check(reads == 2 && error.Message.Contains("physical-console-session-changed")); }
        }
        foreach (uint? replacement in new uint?[] { 2, null })
        {
            reads = 0;
            string expected = replacement.HasValue ? "physical-console-session-changed" : "session-query-failed";
            try
            {
                await WindowsSessionAccess.Watch(deadline.Token,
                    () => active with { SessionId = ++reads == 1 ? 1u : replacement },
                    TimeSpan.FromMilliseconds(1), authorize: _ => { });
                throw new IOException("Watch accepted a different or unknown process session");
            }
            catch (WindowsSessionUnavailableException error) { Check(reads == 2 && error.Reason == expected); }
        }
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();reads=0;
        try{await WindowsSessionAccess.Watch(cancelled.Token,()=>{reads++;return active;});throw new Exception("Watch ignored cancellation");}
        catch(OperationCanceledException){Check(reads==0);}
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleaned = false;
        using (var guard = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            try
            {
                await ElevatedInputWorker.WhileSessionAvailable(guard.Token, async ct =>
                {
                    listening.SetResult();
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    finally { cleaned = true; }
                }, async ct =>
                {
                    await listening.Task.WaitAsync(ct);
                    throw new WindowsSessionUnavailableException("session-locked");
                });
                throw new IOException("Elevated worker ignored the Windows session guard");
            }
            catch (WindowsSessionUnavailableException error) { Check(error.Reason == "session-locked" && cleaned); }
        }
        var timer=Stopwatch.StartNew();var actual=WindowsSessionAccess.Read();timer.Stop();
        Check(actual.SessionId is not null);Check(actual.ConnectionState is >=0 and <=9);
        Check(actual.ThreadDesktop is not null);Check(actual.VisibleWindowStation is not null);
        const int probeReads = 64;
        long allocationStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < probeReads; i++) _ = WindowsSessionAccess.Read();
        Console.WriteLine($"session_probe_reads={probeReads} managed_allocation_bytes={GC.GetAllocatedBytesForCurrentThread() - allocationStart}");
        foreach (var (token, ordinaryAllowed, workerAllowed) in new (WindowsInputToken, bool, bool)[]
        {
            (new(false, false, 0x2000), true, false),
            (new(false, true, 0x2000), false, false),
            (new(true, false, 0x2000), false, false),
            (new(false, false, 0x3000), false, false),
            (new(true, false, 0x3000), false, true),
            (new(true, true, 0x3000), false, false),
            (new(true, false, 0x4000), false, false)
        })
        {
            Check(WindowsInputPrivilege.AllowsOrdinaryHost(token) == ordinaryAllowed);
            Check(WindowsInputPrivilege.AllowsElevatedWorker(token) == workerAllowed);
        }
        bool ordinary = false;
        try { WindowsInputPrivilege.EnsureOrdinaryProcess(); ordinary = true; }
        catch (IOException) { }
        if (ordinary)
        {
            using var readiness = new MemoryStream();
            bool declined = false;
            try
            {
                await ElevatedInputWorker.Run(readiness, Guid.NewGuid(),
                    () => throw new InvalidOperationException("Ordinary worker reached desktop initialization"), CancellationToken.None);
            }
            catch (IOException error) when (error.Message.Contains("high-integrity", StringComparison.Ordinal)) { declined = true; }
            Check(declined && readiness.Length == 0);
            Console.WriteLine("PASS real ordinary process token refused elevated worker before readiness or desktop initialization");
        }
        Console.WriteLine($"PASS {count} Windows session policy/watch/API checks read_ms={timer.Elapsed.TotalMilliseconds:F3}");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(actual));
    }
}
