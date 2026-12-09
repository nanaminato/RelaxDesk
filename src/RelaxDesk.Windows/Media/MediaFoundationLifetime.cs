using System.Runtime.InteropServices;

namespace RelaxDesk.Windows;

public sealed class MediaFoundationLifetime : IDisposable
{
    const uint Version = 0x00020070;
    const uint StartupLite = 1;
    int _disposed;

    MediaFoundationLifetime() { }

    public static MediaFoundationLifetime? TryStart()
    {
        try { return MFStartup(Version, StartupLite) >= 0 ? new MediaFoundationLifetime() : null; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return null; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) MFShutdown();
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFShutdown();
}
