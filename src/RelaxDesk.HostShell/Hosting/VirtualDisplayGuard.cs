using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Hosting;

internal static partial class VirtualDisplayGuard
{
    private const int RestoreHotKey = 1;
    private const int HotKeyMessage = 0x0312;

    internal static bool IsUnlockedConsole()
    {
        var state = WindowsSessionAccess.Read();
        return state.Denial is null && state.Locked == false && state.SessionId == state.ConsoleSessionId;
    }

    internal static int Preflight()
    {
        try
        {
            if (!IsUnlockedConsole()) throw new InvalidOperationException("The physical console is locked or unavailable.");
            var topology = new DisplayTopologyLease();
            if (!topology.MatchesOriginal()) throw new InvalidOperationException("The display topology changed during the probe.");
            Console.WriteLine("PASS physical display snapshot and SetDisplayConfig validation. No display changes applied.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    internal static async Task<bool> RestoreAfterGuardLoss(DisplayTopologyLease topology)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (topology.MatchesOriginal() || topology.Restore()) return true;
            await Task.Delay(150).ConfigureAwait(false);
        }
        DisplayTopologyLease.RestoreSavedConfiguration();
        return topology.MatchesOriginal();
    }

    // Runs on its own process and desktop thread. EOF from the Host shell
    // also requests rollback if the shell terminates without cleanup.
    internal static int Run(bool privacy, string pipeName, uint parentPid)
    {
        if (!pipeName.StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName[PipePrefix.Length..], "N", out _)) return 1;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { pipe.Connect(8000); }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) { return 1; }
        if (!IsExpectedServer(pipe, parentPid)) return 1;
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        // Writes are flushed immediately. The pipe owns the lifetime, including when the peer has exited.
        var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        int Fail(string message)
        {
            try { writer.WriteLine("ERROR " + message.Replace('\r', ' ').Replace('\n', ' ')); }
            catch (IOException) { }
            return 1;
        }
        bool registered = false;
        DisplayTopologyLease? topology = null;
        VirtualDisplayDevice? device = null;
        bool snapshotRestored = false;
        int exitCode = 0;
        using var lease = new Mutex(false, @"Local\RelaxDesk.VirtualDisplayLease");
        try { if (!lease.WaitOne(0)) return Fail("A RelaxDesk virtual display is already active."); }
        catch (AbandonedMutexException) { }

        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                return Fail("Windows requires administrator approval to create a virtual display.");
            if (!IsUnlockedConsole())
                return Fail("A virtual display lease requires the unlocked physical console.");
            // Ctrl+Alt+Shift+F10. Reserve it before touching display paths.
            registered = RegisterHotKey(0, RestoreHotKey, 0x4007, 0x79);
            if (!registered) return Fail("Could not reserve the independent display-restore shortcut.");
            Task<string?> command = reader.ReadLineAsync();
            topology = new DisplayTopologyLease();
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            Task<(VirtualDisplayDevice Device, string InstanceId)> creating = VirtualDisplayDevice.Create(startup.Token);
            while (!creating.IsCompleted && !command.IsCompleted && !ShouldStop()) Thread.Sleep(50);
            if (!creating.IsCompleted) startup.Cancel();
            var created = creating.GetAwaiter().GetResult();
            device = created.Device;
            string? display = null;
            while (!command.IsCompleted && !ShouldStop())
            {
                startup.Token.ThrowIfCancellationRequested();
                if (topology.TryAttach(created.InstanceId, out display)) break;
                Thread.Sleep(150);
            }
            if (display is null || command.IsCompleted || ShouldStop()) return Fail("Virtual display creation was cancelled.");
            var outputs = WindowsDisplays.Enumerate(false, true);
            string? identity = outputs.SingleOrDefault(output => output.Id.Equals(display, StringComparison.OrdinalIgnoreCase))?.Identity;
            if (identity is null || outputs.Count(output => output.Identity == identity) != 1)
                return Fail("The virtual monitor does not have a unique display identity.");
            writer.WriteLine($"READY {display} {identity}");
            bool privateActive = false;
            while (!ShouldStop() && topology.IsIntact(privateActive))
            {
                if (command.IsCompleted)
                {
                    if (!privacy || privateActive || command.GetAwaiter().GetResult() != "PRIVATE") break;
                    command = reader.ReadLineAsync();
                    topology.EnablePrivacy();
                    privateActive = true;
                }
                Thread.Sleep(150);
            }
        }
        catch (OperationCanceledException)
        {
            exitCode = Fail("The virtual monitor did not appear. Check that the signed RelaxDeskVirtualDisplay driver is staged and its device can start.");
        }
        catch (Exception error) { exitCode = Fail(error.Message); }
        finally
        {
            try
            {
                if (device is not null && topology is not null)
                {
                    try { snapshotRestored = topology.Restore(); }
                    catch (Exception error) { Fail(error.Message); }
                }
                device?.Dispose();
                if (snapshotRestored && topology is not null)
                {
                    try { snapshotRestored = topology.MatchesOriginal(); }
                    catch (Exception) { snapshotRestored = false; }
                }
                if (device is not null && topology is not null && !snapshotRestored)
                {
                    // Removal can make the prior physical paths available again.
                    for (int attempt = 0; attempt < 10 && !snapshotRestored; attempt++)
                    {
                        Thread.Sleep(150);
                        try { snapshotRestored = topology.Restore(); }
                        catch (Exception error) { Fail(error.Message); break; }
                    }
                    if (!snapshotRestored)
                    {
                        try { DisplayTopologyLease.RestoreSavedConfiguration(); }
                        catch (Exception error) { Fail(error.Message); }
                        exitCode = Fail("Could not confirm the exact original topology. Windows saved configuration was requested as a fallback.");
                    }
                }
            }
            finally
            {
                if (registered) UnregisterHotKey(0, RestoreHotKey);
                lease.ReleaseMutex();
            }
        }
        return exitCode;
    }

    private static bool ShouldStop() =>
        PeekMessage(out _, 0, HotKeyMessage, HotKeyMessage, 1) || !IsUnlockedConsole();

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
}
