using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Viewer.Input;

internal sealed partial class TextInputWindow : Window
{
    private readonly Func<string, string, bool> _send;
    private readonly Func<string, Task<ClipboardWriteResult>>? _sendClipboard;
    private long _expectedSequence;
    private bool _writing;
    private bool _composing, _closed;
    internal bool Composing => _composing;

    public TextInputWindow(Window owner, Func<string, bool> send)
        : this(owner, (text, _) => send(text)) { }

    public TextInputWindow(
        Window owner,
        Func<string, string, bool> send,
        bool supportsPolicy = false,
        string initialMode = TextInjectionProtocol.ModeAuto,
        Action<string>? onModeChanged = null,
        Func<string, Task<ClipboardWriteResult>>? sendClipboard = null)
    {
        _send = send;
        _sendClipboard = sendClipboard;
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this);
        Owner = owner;
        ModePanel.Visibility = supportsPolicy ? Visibility.Visible : Visibility.Collapsed;
        SelectMode(initialMode);
        ModeSelector.SelectionChanged += (_, _) => onModeChanged?.Invoke(SelectedMode());
        SendClipboard.Visibility = sendClipboard is not null ? Visibility.Visible : Visibility.Collapsed;

        InputMethod.SetIsInputMethodEnabled(Editor, true);
        TextCompositionManager.AddPreviewTextInputStartHandler(Editor, (_, _) => { _composing = true; Refresh(); });
        TextCompositionManager.AddPreviewTextInputUpdateHandler(Editor, (_, _) => { _composing = true; Refresh(); });
        TextCompositionManager.AddPreviewTextInputHandler(Editor, (_, _) => { _composing = false; Dispatcher.BeginInvoke(Refresh); });
        Editor.TextChanged += (_, _) => Refresh();
        Submit.Click += (_, _) =>
        {
            if (_closed || _composing || !InputProtocol.TextValid(Editor.Text)) return;
            string committed = Editor.Text;
            Editor.Clear();
            Refresh();
            _expectedSequence = 0;
            if (!_send(committed, SelectedMode()))
                LocalizedText.Bind(hint, "Text", "Ui.TextInputWindow.Text090");
            Editor.Focus();
        };
        SendClipboard.Click += async (_, _) =>
        {
            if (_closed || _composing || _writing || _sendClipboard is null || !InputProtocol.TextValid(Editor.Text)) return;
            string committed = Editor.Text;
            _writing = true;
            Refresh();
            LocalizedText.Bind(ClipboardHint, "Text", "Ui.TextInputWindow.ClipboardSending");
            var result = await _sendClipboard(committed);
            if (_closed) return;
            _writing = false;
            Refresh();
            LocalizedText.Bind(ClipboardHint, "Text", result switch
            {
                ClipboardWriteResult.Written => "Ui.TextInputWindow.ClipboardSent",
                ClipboardWriteResult.Rejected => "Ui.TextInputWindow.ClipboardRejected",
                _ => "Ui.TextInputWindow.ClipboardUnknown"
            });
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !_composing) { Close(); e.Handled = true; } };
        Loaded += (_, _) => Editor.Focus();
        Closed += (_, _) => { _closed = true; Editor.Clear(); };
    }

    internal void ExpectStatus(long sequence)
    {
        _expectedSequence = sequence;
        LocalizedText.Bind(hint, "Text", "Ui.TextInputWindow.StatusUnknown");
    }

    internal void ShowInjectionStatus(long sequence, string status)
    {
        if (_closed || sequence <= 0 || sequence != _expectedSequence) return;
        _expectedSequence = 0;
        LocalizedText.Bind(hint, "Text", status switch
        {
            TextInjectionProtocol.StatusUnicodeFallback => "Ui.TextInputWindow.StatusUnicodeFallback",
            TextInjectionProtocol.StatusUnavailable => "Ui.TextInputWindow.StatusUnavailable",
            TextInjectionProtocol.StatusPartial => "Ui.TextInputWindow.StatusPartial",
            TextInjectionProtocol.StatusRejected => "Ui.TextInputWindow.StatusRejected",
            TextInjectionProtocol.StatusScancode => "Ui.TextInputWindow.StatusScancode",
            TextInjectionProtocol.StatusUnicode => "Ui.TextInputWindow.StatusUnicode",
            _ => "Ui.TextInputWindow.StatusUnknown"
        });
    }

    private string SelectedMode() =>
        (ModeSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? TextInjectionProtocol.ModeAuto;

    private void SelectMode(string mode)
    {
        for (int i = 0; i < ModeSelector.Items.Count; i++)
        {
            if (ModeSelector.Items[i] is ComboBoxItem item && Equals(item.Tag, mode))
            {
                ModeSelector.SelectedIndex = i;
                return;
            }
        }
        ModeSelector.SelectedIndex = 0;
    }

    private void Refresh()
    {
        bool valid = !_closed && !_composing && InputProtocol.TextValid(Editor.Text);
        Submit.IsEnabled = valid;
        SendClipboard.IsEnabled = valid && !_writing && _sendClipboard is not null;
    }
}
