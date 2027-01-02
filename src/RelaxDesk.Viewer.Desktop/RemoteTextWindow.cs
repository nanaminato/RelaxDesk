using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class RemoteTextWindow : Window
{
    private static readonly string[] Modes = [TextInjectionProtocol.ModeAuto,
        TextInjectionProtocol.ModeScancodePreferred, TextInjectionProtocol.ModeUnicode];

    private long _expected;
    private bool _writing, _closed;
    private TextPresenter? _presenter;
    private bool Composing => !string.IsNullOrEmpty(_presenter?.PreeditText);
    private bool Valid => !_closed && !Composing && InputProtocol.TextValid(_editor.Text);
    private static string Label(string key) => Strings.Get("Ui.TextInputWindow." + key);

    internal RemoteTextWindow(bool policy, string initial, Action<string> changeMode,
        Func<string, string, long> send, Func<string, Task<ClipboardWriteResult>>? write,
        AppearancePalette? palette = null)
    {
        InitializeComponent();
        palette ??= AppearancePalette.For(AppearanceTheme.Light);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        Background = Brush.Parse(palette.Background);
        Foreground = Brush.Parse(palette.Text);
        Resources["InputAccent"] = Brush.Parse(palette.Accent);
        Resources["InputSurface"] = Brush.Parse(palette.Surface);
        SizeChanged += (_, _) => _body.Margin = new(Bounds.Width < 440 || Bounds.Height < 330 ? 12 : 20);
        _hint.Foreground = _modeLabel.Foreground = _clipboardHint.Foreground = Brush.Parse(palette.Secondary);
        _editor.Background = _mode.Background = Brush.Parse(palette.Surface);
        _editor.Foreground = _mode.Foreground = Brush.Parse(palette.Text);
        InputMethod.SetIsInputMethodEnabled(_editor, true);
        Title = Label("Text144");
        _hint.Text = Label("Text095");
        _modeLabel.Text = Label("ModeLabel");
        _modePanel.IsVisible = policy;
        _mode.ItemsSource = new[] { Label("ModeAuto"), Label("ModeScancode"), Label("ModeUnicode") };
        _mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, initial));
        _mode.SelectionChanged += (_, _) => { if (_mode.SelectedIndex >= 0) changeMode(Modes[_mode.SelectedIndex]); };
        _clipboard.Content = Label("SendClipboard");
        _clipboard.IsVisible = write is not null;
        _submit.Content = Label("Text143");
        _editor.MaxLength = InputProtocol.MaximumTextUnits;

        _editor.TemplateApplied += (_, args) =>
        {
            if (_presenter is not null) _presenter.PropertyChanged -= CompositionChanged;
            _presenter = args.NameScope.Find("PART_TextPresenter") as TextPresenter ?? _editor.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
            if (_presenter is not null) _presenter.PropertyChanged += CompositionChanged;
            Refresh();
        };
        _editor.TextChanged += (_, _) => Refresh();
        _submit.Click += (_, _) =>
        {
            if (!Valid || _mode.SelectedIndex < 0) return;
            var text = _editor.Text!;
            _editor.Text = "";
            Refresh();
            _expected = send(text, Modes[_mode.SelectedIndex]);
            _hint.Text = Label(_expected == 0 ? "Text090" : policy ? "StatusUnknown" : "Text095");
            _editor.Focus();
        };
        _clipboard.Click += async (_, _) =>
        {
            if (!Valid || _writing || write is null) return;
            _writing = true;
            Refresh();
            _clipboardHint.Text = Label("ClipboardSending");
            ClipboardWriteResult result;
            try { result = await write(_editor.Text!); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
            { result = ClipboardWriteResult.Unknown; }
            if (_closed) return;
            _writing = false;
            _clipboardHint.Text = Label(result switch
            {
                ClipboardWriteResult.Written => "ClipboardSent",
                ClipboardWriteResult.Rejected => "ClipboardRejected",
                _ => "ClipboardUnknown"
            });
            Refresh();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Composing) return;
            e.Handled = true;
            if (_mode.IsDropDownOpen) _mode.IsDropDownOpen = false;
            else Close();
        };
        Opened += (_, _) => _editor.Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            if (_presenter is not null) _presenter.PropertyChanged -= CompositionChanged;
            _editor.Text = "";
        };
        Refresh();
    }

    private void CompositionChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.PreeditTextProperty) Refresh();
    }

    private void Refresh()
    {
        _submit.IsEnabled = Valid;
        _clipboard.IsEnabled = Valid && !_writing && _clipboard.IsVisible;
    }

    internal void Report(long sequence, string status)
    {
        if (_closed || sequence <= 0 || sequence != _expected) return;
        _expected = 0;
        _hint.Text = Label(status switch
        {
            TextInjectionProtocol.StatusUnicodeFallback => "StatusUnicodeFallback",
            TextInjectionProtocol.StatusUnavailable => "StatusUnavailable",
            TextInjectionProtocol.StatusPartial => "StatusPartial",
            TextInjectionProtocol.StatusRejected => "StatusRejected",
            TextInjectionProtocol.StatusScancode => "StatusScancode",
            TextInjectionProtocol.StatusUnicode => "StatusUnicode",
            _ => "StatusUnknown"
        });
    }
}
