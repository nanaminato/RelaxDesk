using Avalonia.Controls;
using Avalonia.Threading;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private double _volume = 1;
    private bool _audioMuted;
    private readonly Button _audioButton = new() { IsVisible = false };
    private readonly MenuFlyout _audioMenu = new();
    private readonly ProgressBar _micMeter = new() { Maximum = 1, Height = 6, Width = 120 };
    private readonly StackPanel _micLevel = new() { IsVisible = false, Spacing = 4 };

    private Button BuildAudioMenu()
    {
        _audioButton.Flyout = _audioMenu;
        _micLevel.Children.Add(new TextBlock { Text = Strings.Get("Microphone.InputLevel") });
        _micLevel.Children.Add(_micMeter);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        void Refresh()
        {
            UpdateAudio(_current?.Playback is not null);
            var mic = _current?.Microphone;
            var capture = mic?.Capture;
            _micLevel.IsVisible = capture is not null && _current?.CanCapture == true;
            _micMeter.Value = capture?.Peak ?? 0;
            if (capture is not null)
                _microphoneButton.Content = _micStatus.Text = Strings.Get(capture.Recovering ? "Microphone.Recovering" :
                    !capture.HasSentCurrentCapture ? "Microphone.Starting" :
                    mic!.Muted ? "Microphone.Muted" : mic.Status);
        }
        timer.Tick += (_, _) =>
        {
            Refresh();
            if (!_sessionMenu.IsOpen && _current?.Microphone?.Capture is null) timer.Stop();
        };
        _sessionMenu.Opening += (_, _) => { timer.Interval = TimeSpan.FromMilliseconds(100); Refresh(); timer.Start(); };
        _sessionMenu.Closed += (_, _) =>
        {
            if (_current?.Microphone?.Capture is not null) timer.Interval = TimeSpan.FromMilliseconds(250);
            else timer.Stop();
        };
        Closed += (_, _) => timer.Stop();
        return _audioButton;
    }

    private void UpdateAudio(bool available)
    {
        if (_audioButton.IsEnabled == available && _audioButton.Content is not null) return;
        _audioButton.IsEnabled = available;
        RebuildAudioMenu();
    }

    private void RebuildAudioMenu()
    {
        _audioMenu.Items.Clear();
        _audioButton.Content = !_audioButton.IsEnabled ? Strings.Get("Ui.SessionToolbar.Text165") :
            _audioMuted ? Strings.Get("Ui.SessionToolbar.Text163") :
            Strings.Format("Ui.SessionToolbar.Text162", _volume * 100);
        if (!_audioButton.IsEnabled) return;

        PopulateLevels(_audioMenu, _volume, _audioMuted, (volume, muted) =>
        {
            _volume = volume;
            _audioMuted = muted;
            _current?.SetVolume(volume, muted);
            _sessionMenu.Hide();
            RebuildAudioMenu();
        });
    }

    private static void PopulateLevels(MenuFlyout menu, double volume, bool muted, Action<double, bool> adjust)
    {
        menu.Items.Clear();
        void Add(string label, bool selected, Action change)
        {
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.CheckBox, IsChecked = selected };
            item.Click += (_, _) => change();
            menu.Items.Add(item);
        }
        Add(Strings.Get("Ui.SessionToolbar.Text504"), muted, () => adjust(volume, !muted));
        foreach (int percent in new[] { 0, 25, 50, 75, 100 })
        {
            double value = percent / 100d;
            Add(Strings.Format("Ui.SessionToolbar.Text505", percent), Math.Abs(volume - value) < .001, () => adjust(value, muted));
        }
    }
}
