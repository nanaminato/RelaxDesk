using System.Windows;
using System.Windows.Input;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Viewer.Verification;

internal static class OfficeMotionTarget
{
    public static void Run(Application app, int framesPerSecond)
    {
        WindowsSessionAccess.EnsureAllowed();
        var fixture = new OfficeMotionCaptureFixture(OfficeMotionCaptureFixture.TargetSequenceBits,
            integerScroll: true, inverseMarkerRow: true, framesPerSecond: framesPerSecond);
        var window = fixture.CreateWindow();
        window.Title = "RelaxDesk office motion target";
        window.ShowActivated = true;
        using var displayState = new OfficeMotionDisplayState(window);
        int sequence = 1;
        fixture.ShowFrame(sequence);
        using var clock = new OfficeMotionClock(window.Dispatcher, () =>
        {
            sequence = sequence == OfficeMotionCaptureFixture.TargetLastSequence ? 1 : sequence + 1;
            fixture.ShowFrame(sequence);
        }, framesPerSecond);
        window.Loaded += (_, _) =>
        {
            clock.Start();
            Console.WriteLine("office_motion_target ready");
        };
        window.PreviewKeyDown += (_, key) =>
        {
            if (key.Key != Key.Escape) return;
            key.Handled = true;
            window.Close();
        };
        window.Closed += (_, _) =>
        {
            clock.Stop();
            displayState.Report();
        };
        app.Run(window);
    }
}
