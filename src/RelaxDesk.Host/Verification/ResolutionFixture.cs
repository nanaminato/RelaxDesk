using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.Host.Media;

// Loopback test-displays only. Never call the Windows display APIs.
internal sealed class ResolutionFixture(DisplayInfo[] initial) : IResolutionModes
{
    private DisplayInfo[] _current = initial.ToArray();

    public DisplayInfo[] ReadTopology() => Volatile.Read(ref _current);
    public DesktopSize[] Available(DisplayInfo display) => [new(640, 360), new(512, 320)];

    public bool Apply(DisplayInfo display, DesktopSize size, bool restoring)
    {
        var next = ReadTopology().Select(d => d == display
            ? d with { Bounds = d.Bounds with { Width = size.Width, Height = size.Height } } : d).ToArray();
        Volatile.Write(ref _current, next);
        if (restoring && next.SequenceEqual(initial)) Console.WriteLine("test_resolution_restored");
        return true;
    }
}
