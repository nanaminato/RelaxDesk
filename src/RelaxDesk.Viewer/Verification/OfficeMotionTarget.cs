using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal static class OfficeMotionTarget
{
    public static void Run(Application app)
    {
        WindowsSessionAccess.EnsureAllowed();
        var fixture = new OfficeMotionCaptureFixture(OfficeMotionCaptureFixture.TargetSequenceBits,
            integerScroll: true, inverseMarkerRow: true);
        var window = fixture.CreateWindow();
        window.Title = "RelaxDesk office motion target";
        window.ShowActivated = true;
        int sequence = 1;
        fixture.ShowFrame(sequence);
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1d / 30) };
        timer.Tick += (_, _) =>
        {
            sequence = sequence == OfficeMotionCaptureFixture.TargetLastSequence ? 1 : sequence + 1;
            fixture.ShowFrame(sequence);
        };
        window.Loaded += (_, _) =>
        {
            timer.Start();
            Console.WriteLine("office_motion_target ready");
        };
        window.PreviewKeyDown += (_, key) =>
        {
            if (key.Key != Key.Escape) return;
            key.Handled = true;
            window.Close();
        };
        window.Closed += (_, _) => timer.Stop();
        app.Run(window);
    }
}
