using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Windows.Media;

// One timer per capture worker. The cancellation handle is borrowed from the session.
public sealed class VideoFrameWait : IDisposable
{
    private const uint HighResolution = 0x00000002;
    private const uint TimerModifyState = 0x00000002;
    private const uint Synchronize = 0x00100000;
    private readonly WaitHandle _cancellation;
    private readonly WaitHandle[]? _waits;

    public VideoFrameWait(CancellationToken stop)
    {
        _cancellation = stop.WaitHandle;
        var native = CreateWaitableTimerExW(0, 0, HighResolution, TimerModifyState | Synchronize);
        if (native.IsInvalid)
        {
            native.Dispose();
            return;
        }
        _waits = [_cancellation, new TimerHandle(native)];
    }

    public bool WaitForCancellation(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return _cancellation.WaitOne(0);
        long dueTime = -delay.Ticks;
        if (_waits is not null && SetWaitableTimer(_waits[1].SafeWaitHandle, in dueTime, 0, 0, 0, false))
        {
            // A missed timer signal must not park the producer until disconnect.
            int timeout = (int)Math.Min(int.MaxValue, Math.Ceiling(delay.TotalMilliseconds) + 8);
            return WaitHandle.WaitAny(_waits, timeout) == 0;
        }
        return _cancellation.WaitOne(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)));
    }

    public void Dispose() => _waits?[1].Dispose();

    private sealed class TimerHandle : WaitHandle
    {
        public TimerHandle(SafeWaitHandle native) => SafeWaitHandle = native;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, nint callback,
        nint callbackArgument, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
