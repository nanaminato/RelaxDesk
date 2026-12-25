using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Viewer.Input;

internal sealed partial class TextInputWindow : Window
{
    private readonly Func<string, string, bool> _send;
    private readonly Func<string, bool>? _sendClipboard;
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
        Func<string, bool>? sendClipboard = null)
    {
        _send = send;
        _sendClipboard = sendClipboard;
        InitializeComponent();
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
            if (!_send(committed, SelectedMode()))
                LocalizedText.Bind(hint, "Text", "Ui.TextInputWindow.Text090");
            Editor.Focus();
        };
        SendClipboard.Click += (_, _) =>
        {
            if (_closed || _composing || _sendClipboard is null || !InputProtocol.TextValid(Editor.Text)) return;
            string committed = Editor.Text;
            if (_sendClipboard(committed))
                LocalizedText.Bind(hint, "Text", "Ui.TextInputWindow.ClipboardSent");
            else
                LocalizedText.Bind(hint, "Text", "Ui.TextInputWindow.Text090");
            Editor.Focus();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !_composing) { Close(); e.Handled = true; } };
        Loaded += (_, _) => Editor.Focus();
        Closed += (_, _) => { _closed = true; Editor.Clear(); };
    }

    internal void ShowInjectionStatus(string status)
    {
        if (_closed) return;
        string? key = status switch
        {
            TextInjectionProtocol.StatusUnicodeFallback => "Ui.TextInputWindow.StatusUnicodeFallback",
            TextInjectionProtocol.StatusUnavailable => "Ui.TextInputWindow.StatusUnavailable",
            _ => null
        };
        if (key is not null)
            LocalizedText.Bind(hint, "Text", key);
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
        SendClipboard.IsEnabled = valid && _sendClipboard is not null;
    }
}
