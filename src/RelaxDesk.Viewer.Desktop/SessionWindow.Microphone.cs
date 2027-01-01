using Avalonia.Controls;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly MicrophoneDevices _micDevices = new();
    private readonly Button _microphoneButton = new() { Content = Strings.Get("Desktop.MicUnavailable"), IsEnabled = false };
    private readonly CheckBox _muteMic = new() { Content = Strings.Get("Desktop.MicMute"), IsVisible = false };
    private readonly Slider _micGain = new() { Minimum = 0, Maximum = 1, Value = 1, Width = 90, IsVisible = false };
    private readonly TextBlock _micStatus = new() { IsVisible = false };
    private readonly DesktopMicrophoneMonitor _monitor = new();

    private void ConfigureMicrophone()
    {
        _microphoneButton.Click += (_, _) =>
        {
            if (_current is not { } attempt) return;
            attempt.ToggleMicrophone(RefreshMicrophone, () => _monitor.Start(this, attempt.Microphone), _monitor.Stop);
        };
        _muteMic.IsCheckedChanged += (_, _) => Adjust();
        _micGain.ValueChanged += (_, _) => Adjust();

        void Adjust()
        {
            _current?.Microphone.Adjust(_micGain.Value, _muteMic.IsChecked == true);
            RefreshMicrophone();
        }
    }

    private void RefreshMicrophone()
    {
        var attempt = _current;
        var mic = attempt?.Microphone;
        bool pending = mic?.Lifetime is not null;
        bool capture = attempt?.CanCapture == true;
        bool query = attempt?.CanQueryMicrophone == true;
        _micDevices.Bind(capture ? mic : null);
        _microphoneButton.IsEnabled = capture || query;
        _microphoneButton.Content = pending ? (capture ? Strings.Get("Microphone.Disable") : Strings.Get("Desktop.CancelQuery")) : capture ? Strings.Get("Microphone.Enable") :
            query ? Strings.Get("Desktop.MicQuery") : Strings.Get("Desktop.MicUnavailable");
        _muteMic.IsVisible = _micGain.IsVisible = capture && pending;
        _micStatus.IsVisible = mic is not null && (pending || query || mic.Status is not ("Microphone.Off" or "Microphone.Unsupported"));
        _micStatus.Text = mic is null ? "" : Strings.Get(mic.Muted && mic.Status == "Microphone.Active" ?
            "Microphone.Muted" : mic.Status);
        if (mic is null)
        {
            _muteMic.IsChecked = false;
            _micGain.Value = 1;
        }
    }

}
