using System.Runtime.InteropServices;
using System.Text;

namespace RelaxDesk.Windows.Display;

// The handle owns the software device. Closing it removes only this instance.
public sealed class VirtualDisplayDevice : IDisposable
{
    public const string HardwareId = "RelaxDeskVirtualDisplay";
    private nint _handle;

    private VirtualDisplayDevice(nint handle) => this._handle = handle;

    public static Task<(VirtualDisplayDevice Device, string InstanceId)> Create(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            var instance = new StringBuilder(200);
            int result = CreateNative(Guid.NewGuid().ToString("N"), instance, (uint)instance.Capacity, out nint handle);
            if (result < 0)
                throw new InvalidOperationException($"Virtual display enumeration failed (0x{result:X8}).",
                    Marshal.GetExceptionForHR(result));

            var device = new VirtualDisplayDevice(handle);
            if (cancellation.IsCancellationRequested)
            {
                device.Dispose();
                cancellation.ThrowIfCancellationRequested();
            }
            return (device, instance.ToString());
        }, cancellation);

    public void Dispose()
    {
        nint device = Interlocked.Exchange(ref _handle, 0);
        if (device != 0) SwDeviceClose(device);
    }

    [DllImport("RelaxDesk.Native.dll", EntryPoint = "rd_virtual_display_create",
        CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateNative(string id, StringBuilder instance, uint capacity, out nint device);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern void SwDeviceClose(nint device);
}
