using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RelaxPack.Bootstrapper;

internal sealed unsafe partial class InstallerProgress : IDisposable
{
    private nint instance;
    private bool started;
    private long lastPoll;
    private long lastReport;
    private string? lastPath;
    private VTable* Methods => *(VTable**)instance;

    public InstallerProgress(string title, string initialMessage, string cancellingMessage, int count)
    {
        // The console entry point can already be initialized as MTA by the runtime.
        ThrowOnFailure(CoInitializeEx(0, 0));
        try
        {
            var clsid = new Guid("F8383852-FCD3-11D1-A6B9-006097DF5BD4");
            var iid = new Guid("EBBC7C04-315E-11D2-B62F-006097DF5BD4");
            ThrowOnFailure(CoCreateInstance(in clsid, 0, 1, in iid, out instance));
            fixed (char* caption = title)
                ThrowOnFailure(Methods->SetTitle(instance, caption));
            fixed (char* message = cancellingMessage)
                ThrowOnFailure(Methods->SetCancelMessage(instance, message, 0));
            const uint noTime = 4;
            const uint noMinimize = 8;
            const uint marquee = 32;
            ThrowOnFailure(Methods->Start(instance, 0, 0, noTime | noMinimize | (count == 0 ? marquee : 0), 0));
            started = true;
            SetMessage(initialMessage);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void ReportBytes(long copied, long total, string path)
    {
        long now = Stopwatch.GetTimestamp();
        bool newPath = !string.Equals(path, lastPath, StringComparison.Ordinal);
        if (!newPath && copied != total && Stopwatch.GetElapsedTime(lastReport, now).TotalMilliseconds < 50)
            return;
        lastReport = now;
        Methods->SetProgress64(instance, (ulong)copied, (ulong)Math.Max(total, 1));
        if (newPath)
        {
            SetMessage(path);
            lastPath = path;
        }
    }

    private void SetMessage(string message)
    {
        fixed (char* line = message)
            Methods->SetLine(instance, 1, line, 1, 0);
    }

    public void PollCancellation()
    {
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(lastPoll, now).TotalMilliseconds < 50)
            return;
        lastPoll = now;
        CheckCancellation();
    }

    public void CheckCancellation()
    {
        if (Methods->HasUserCancelled(instance) != 0)
            throw new OperationCanceledException();
    }

    public void StopForCommit()
    {
        CheckCancellation();
        Stop();
    }

    private void Stop()
    {
        if (started)
        {
            started = false;
            Methods->Stop(instance);
        }
    }

    public void Dispose()
    {
        Stop();
        if (instance != 0)
        {
            Methods->Release(instance);
            instance = 0;
        }
        CoUninitialize();
    }

    private static void ThrowOnFailure(int result)
    {
        if (result < 0)
            throw new IOException($"Could not open Windows installer progress (0x{result:X8}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VTable
    {
        public nint QueryInterface;
        public nint AddRef;
        public delegate* unmanaged[Stdcall]<nint, uint> Release;
        public delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, int> Start;
        public delegate* unmanaged[Stdcall]<nint, int> Stop;
        public delegate* unmanaged[Stdcall]<nint, char*, int> SetTitle;
        public nint SetAnimation;
        public delegate* unmanaged[Stdcall]<nint, int> HasUserCancelled;
        public nint SetProgress;
        public delegate* unmanaged[Stdcall]<nint, ulong, ulong, int> SetProgress64;
        public delegate* unmanaged[Stdcall]<nint, uint, char*, int, nint, int> SetLine;
        public delegate* unmanaged[Stdcall]<nint, char*, nint, int> SetCancelMessage;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
