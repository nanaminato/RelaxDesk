using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class RemoteTextWindow : Window
{
    private static readonly string[] Modes = [TextInjectionProtocol.ModeAuto,
        TextInjectionProtocol.ModeScancodePreferred, TextInjectionProtocol.ModeUnicode];
    private readonly TextBox _editor = new()
    {
        AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap,
        VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 90, MaxLength = InputProtocol.MaximumTextUnits
    };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap, Text = Label("Text095") };
    private readonly TextBlock _clipboardHint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _submit = new() { Content = Label("Text143"), MinWidth = 104 };
    private readonly Button _clipboard = new() { Content = Label("SendClipboard"), MinWidth = 120, Margin = new(0, 0, 8, 0) };
    private readonly ComboBox _mode = new() { ItemsSource = new[] { Label("ModeAuto"), Label("ModeScancode"),
        Label("ModeUnicode") }, HorizontalAlignment = HorizontalAlignment.Stretch };
    private long _expected;
    private bool _writing, _closed;
    private TextPresenter? _presenter;
    private bool Composing => !string.IsNullOrEmpty(_presenter?.PreeditText);
    private bool Valid => !_closed && !Composing && InputProtocol.TextValid(_editor.Text);
    private static string Label(string key) => Strings.Get("Ui.TextInputWindow." + key);

    internal RemoteTextWindow(bool policy, string initial, Action<string> changeMode,
        Func<string, string, long> send, Func<string, Task<ClipboardWriteResult>>? write)
    {
        Title = Label("Text144");
        Width = 500;
        Height = 380;
        MinWidth = 380;
        MinHeight = 340;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, initial));
        _mode.SelectionChanged += (_, _) => { if (_mode.SelectedIndex >= 0) changeMode(Modes[_mode.SelectedIndex]); };
        _clipboard.IsVisible = write is not null;
        _submit.Classes.Add("accent");
        var selector = new DockPanel { IsVisible = policy, Margin = new(0, 10, 0, 0), Children =
        {
            new TextBlock { Text = Label("ModeLabel"), Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center }, _mode
        }};
        var header = new StackPanel { Margin = new(0, 0, 0, 10), Children = { _hint, selector } };
        var footer = new StackPanel { Children = { _clipboardHint,
            new WrapPanel { Margin = new(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
                Children = { _clipboard, _submit } } } };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel { Margin = new(20), Children = { header, footer, _editor } };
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
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !Composing) { e.Handled = true; Close(); } };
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
