using Avalonia.Controls;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly MicrophoneDevices _micDevices = new();
    private readonly Button _microphoneButton = new() { Content = Strings.Get("Desktop.MicUnavailable"), IsEnabled = false };
    private readonly MenuFlyout _gainMenu = new();
    private readonly Button _micGain = new() { IsVisible = false };
    private Action? _saveMic;
    private readonly TextBlock _micStatus = new() { IsVisible = false };
    private readonly DesktopMicrophoneMonitor _monitor = new();

    private void ConfigureMicrophone()
    {
        _microphoneButton.Click += (_, _) =>
        {
            if (_current is not { } attempt) return;
            attempt.ToggleMicrophone(RefreshMicrophone, () => _monitor.Start(this, attempt.Microphone), _monitor.Stop);
        };
        _micDevices.SelectionChanged = () => _saveMic?.Invoke();
        _micGain.Flyout = _gainMenu;
        _gainMenu.Opening += (_, _) =>
        {
            if (_current is not { CanCapture: true } attempt) return;
            var mic = attempt.Microphone;
            PopulateLevels(_gainMenu, mic.Gain, mic.Muted, (gain, muted) =>
            {
                if (_current != attempt || !attempt.CanCapture) return;
                mic.Adjust(gain, muted);
                _saveMic?.Invoke();
                RefreshMicrophone();
            });
        };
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
        _micGain.IsVisible = capture;
        if (mic is not null)
            _micGain.Content = mic.Muted ? Strings.Get("Microphone.Muted") :
                Strings.Get("Microphone.InputLevel") + " · " + Strings.Format("Ui.SessionToolbar.Text505", mic.Gain * 100);
        _micStatus.IsVisible = mic is not null && (pending || query || mic.Status is not ("Microphone.Off" or "Microphone.Unsupported"));
        _micStatus.Text = mic is null ? "" : Strings.Get(mic.Muted && mic.Status == "Microphone.Active" ?
            "Microphone.Muted" : mic.Status);
        if (mic is null)
        {
            _gainMenu.Items.Clear();
            _micLevel.IsVisible = false;
        }
    }

}
