using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Windows;

// One timer per capture worker. The cancellation handle is borrowed from the session.
public sealed class VideoFrameWait : IDisposable
{
    const uint HighResolution = 0x00000002;
    const uint TimerModifyState = 0x00000002;
    const uint Synchronize = 0x00100000;
    readonly WaitHandle _cancellation;
    readonly WaitHandle[]? _waits;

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
            return WaitHandle.WaitAny(_waits) == 0;
        return _cancellation.WaitOne(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)));
    }

    public void Dispose() => _waits?[1].Dispose();

    sealed class TimerHandle : WaitHandle
    {
        public TimerHandle(SafeWaitHandle native) => SafeWaitHandle = native;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, nint callback,
        nint callbackArgument, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
