using Avalonia.Controls;
using Avalonia.Layout;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly MicrophoneDevices _micDevices = new();
    private readonly Button _microphoneButton = new() { Content = Strings.Get("Microphone.Unsupported"), IsEnabled = false };
    private readonly Button _micPower = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _micLevels = new();
    private ViewerMicrophone? _micOwner;
    private Action? _saveMic;
    private readonly TextBlock _micStatus = new() { IsVisible = false };
    private readonly DesktopMicrophoneMonitor _monitor = new();

    private void ConfigureMicrophone()
    {
        var choices = new StackPanel
        {
            Children = { SessionItem(_micPower, ""), _micLevel, SessionItem(_micDevices.Button, ""), _micLevels }
        };
        var menu = SessionSubmenu(choices);
        ConfigureSessionNavigation(choices, menu, nested: true);
        _micLevels.PointerEntered += (_, _) => _micDevices.Button.Flyout?.Hide();
        _microphoneButton.Flyout = menu;

        _micPower.Click += (_, _) =>
        {
            if (_current is not { } attempt || attempt.Microphone != _micOwner ||
                (!attempt.CanCapture && !attempt.CanQueryMicrophone)) return;
            _sessionMenu.Hide();
            attempt.ToggleMicrophone(RefreshMicrophone, () => _monitor.Start(this, attempt.Microphone), _monitor.Stop);
        };
        _micDevices.SelectionChanged = () =>
        {
            _sessionMenu.Hide();
            _saveMic?.Invoke();
        };
        _sessionMenu.Opening += (_, _) => RefreshMicrophone();
    }

    private void RefreshMicrophone()
    {
        var attempt = _current;
        UpdateMicrophoneMenu(attempt?.Microphone, attempt?.CanCapture == true,
            attempt?.CanQueryMicrophone == true, () => attempt is not null && attempt == _current && attempt.CanCapture);
    }

    private void UpdateMicrophoneMenu(ViewerMicrophone? mic, bool capture, bool query, Func<bool> stillAuthorized)
    {
        bool pending = mic?.Lifetime is not null;
        if (_micOwner != mic || !capture && !query) _microphoneButton.Flyout?.Hide();
        _micOwner = mic;
        _micDevices.Bind(capture ? mic : null);
        _microphoneButton.IsEnabled = capture || query;
        _micPower.Content = Strings.Get(capture
            ? pending ? "Microphone.Disable" : "Microphone.Enable"
            : pending ? "Common.Cancel" : "Microphone.RefreshStatus");
        _micStatus.IsVisible = mic is not null && (pending || query || mic.Status is not ("Microphone.Off" or "Microphone.Unsupported"));
        _micStatus.Text = mic is null ? "" : Strings.Get(mic.Muted && mic.Status == "Microphone.Active" ?
            "Microphone.Muted" : mic.Status);
        _microphoneButton.Content = mic is null ? Strings.Get("Microphone.Unsupported") : _micStatus.Text;
        _micLevel.IsVisible = capture && mic?.Capture is not null;
        _micLevels.Children.Clear();
        if (!capture || mic is null) return;

        void Add(string label, double? gain)
        {
            var option = new Avalonia.Controls.Primitives.ToggleButton { Content = label, IsChecked = gain is double value
                ? Math.Abs(mic.Gain - value) < .001 : mic.Muted };
            option.Click += (_, _) =>
            {
                if (_micOwner != mic || !_micLevels.Children.Contains(option) || !stillAuthorized()) return;
                mic.Adjust(gain ?? mic.Gain, gain.HasValue ? mic.Muted : !mic.Muted);
                _saveMic?.Invoke();
                _sessionMenu.Hide();
                UpdateMicrophoneMenu(mic, capture, query, stillAuthorized);
            };
            _micLevels.Children.Add(SessionItem(option, ""));
        }
        Add(Strings.Get("Ui.SessionToolbar.Text504"), null);
        foreach (int percent in new[] { 0, 25, 50, 75, 100 })
            Add(Strings.Format("Ui.SessionToolbar.Text505", percent), percent / 100d);
    }
}
