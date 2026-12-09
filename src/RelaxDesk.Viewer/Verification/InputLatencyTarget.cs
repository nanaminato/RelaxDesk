using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RelaxDesk.Viewer.Verification;

// Passive target for an external camera to observe through either remote client.
internal sealed class InputLatencyTarget : Window
{
    private readonly TextBlock _status = new() { FontSize = 24, Margin = new Thickness(0, 0, 0, 12) };
    private bool _triggered;

    internal Border Marker { get; } = new() { Focusable = true };
    internal int Responses { get; private set; }

    public InputLatencyTarget()
    {
        Title = "Input latency target";
        Width = 640;
        Height = 420;
        MinWidth = 440;
        MinHeight = 270;

        var panel = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(_status, Dock.Top);
        panel.Children.Add(_status);
        panel.Children.Add(Marker);
        Content = panel;
        Activated += (_, _) => Marker.Focus();
        PreviewKeyDown += (_, input) =>
        {
            if (input.Key is not (Key.F7 or Key.F8)) return;
            input.Handled = true;
            if (input.IsRepeat) return;
            if (input.Key == Key.F7) ShowState(false);
            else Trigger();
        };
        Marker.PreviewMouseLeftButtonDown += (_, input) =>
        {
            input.Handled = true;
            Trigger();
        };
        ShowState(false);
    }

    private void Trigger()
    {
        if (_triggered) return;
        Responses++;
        ShowState(true);
    }

    private void ShowState(bool received)
    {
        _triggered = received;
        Marker.Background = received ? Brushes.White : Brushes.Black;
        _status.Text = received ? $"Response {Responses} · F7 to reset" : $"Ready for {Responses + 1} · F8 or click the target";
    }
}
