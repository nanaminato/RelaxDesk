using Avalonia.Controls;
using Avalonia.Input;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class RemoteTextWindow
{
    internal static async Task Verify(Window owner)
    {
        var sent = new List<(string Text, string Mode)>();
        string? selected = null;
        int writes = 0;
        var ack = new TaskCompletionSource<ClipboardWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new RemoteTextWindow(true, TextInjectionProtocol.ModeAuto, mode => selected = mode,
            (text, mode) => { sent.Add((text, mode)); return sent.Count; }, _ => { writes++; return ack.Task; });
        const string sample = "\u4e2d\u6587\n\t\U0001F642";
        try
        {
            dialog.Show(owner);
            await Task.Delay(120);
            if (dialog._presenter is null || dialog._submit.IsEnabled || !dialog._mode.IsEffectivelyVisible)
                throw new IOException($"Text presenter={dialog._presenter is not null} submit={dialog._submit.IsEnabled} mode={dialog._mode.IsEffectivelyVisible}");
            if (!InputMethod.GetIsInputMethodEnabled(dialog._editor) || !dialog._editor.AcceptsReturn ||
                !dialog._editor.AcceptsTab || dialog._clipboard.IsEnabled || dialog._mode.ItemCount != 3)
                throw new IOException("Incorrect local IME or input mode configuration");
            dialog._mode.IsDropDownOpen = true;
            await Task.Delay(80);
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape });
            if (!dialog.IsVisible || dialog._mode.IsDropDownOpen) throw new IOException("Escape did not dismiss the mode list");
            dialog._editor.Focus();
            dialog._editor.Text = sample;
            dialog._mode.SelectedIndex = 2;
            await Task.Delay(50);
            if (!dialog._submit.IsEnabled || selected != TextInjectionProtocol.ModeUnicode || sent.Count > 0)
                throw new IOException("Unexpected text staging");
            dialog._presenter.PreeditText = "pin";
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape });
            if (!dialog.IsVisible) throw new IOException("Escape closed the editor during IME composition");
            dialog._submit.RaiseEvent(new(Button.ClickEvent));
            dialog._clipboard.RaiseEvent(new(Button.ClickEvent));
            if (dialog._submit.IsEnabled || dialog._clipboard.IsEnabled || sent.Count != 0 || writes != 0)
                throw new IOException("Uncommitted input escaped");
            dialog._presenter.PreeditText = null;
            dialog._clipboard.RaiseEvent(new(Button.ClickEvent));
            dialog._clipboard.RaiseEvent(new(Button.ClickEvent));
            if (writes != 1 || dialog._editor.Text != sample) throw new IOException("Duplicate clipboard request");
            ack.SetResult(ClipboardWriteResult.Written);
            await Task.Delay(50);
            if (dialog._clipboardHint.Text != Label("ClipboardSent")) throw new IOException("Clipboard confirmation missing");
            dialog._submit.RaiseEvent(new(Button.ClickEvent));
            dialog._submit.RaiseEvent(new(Button.ClickEvent));
            if (sent.Count != 1 || sent[0] != (sample, selected) || dialog._editor.Text != "")
                throw new IOException("Committed input changed or sent twice");
            dialog._editor.Text = "second";
            dialog._submit.RaiseEvent(new(Button.ClickEvent));
            dialog.Report(1, TextInjectionProtocol.StatusRejected);
            if (dialog._hint.Text != Label("StatusUnknown")) throw new IOException("Stale status accepted");
            dialog.Report(2, TextInjectionProtocol.StatusPartial);
            if (dialog._hint.Text != Label("StatusPartial")) throw new IOException("Partial input status lost");
            dialog._editor.Text = "discard";
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            await Task.Delay(100);
            if (dialog._editor.Bounds.Height < 54 || dialog._submit.Bounds.Width < 104 ||
                dialog._clipboard.Bounds.Width < 120)
                throw new IOException("Text window clipped at minimum size");
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape });
            if (dialog.IsVisible) throw new IOException("Escape did not close the editor");
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
        if (!string.IsNullOrEmpty(dialog._editor.Text)) throw new IOException("Text retained after close");
        var legacy = new RemoteTextWindow(false, selected!, _ => { }, (_, _) => 0, null);
        try
        {
            legacy.Show(owner);
            await Task.Delay(100);
            if (legacy._mode.IsEffectivelyVisible || legacy._clipboard.IsEffectivelyVisible)
                throw new IOException("Unsupported options visible");
            legacy._editor.Text = "test";
            legacy._submit.RaiseEvent(new(Button.ClickEvent));
            if (legacy._hint.Text != Label("Text090")) throw new IOException("Send failure not reported");
        }
        finally { legacy.Close(); }
        Console.WriteLine("PASS committed text, preedit isolation, clipboard acknowledgement, no duplicate, status order and legacy UI");
    }
}
