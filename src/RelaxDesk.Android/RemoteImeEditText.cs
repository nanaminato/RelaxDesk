using Android.Content;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Java.Lang;

namespace RelaxDesk.Mobile;

/// <summary>
/// Off-screen editor that keeps the local IME connected while text commits,
/// composing updates, surrounding deletions, and synthetic IME KeyEvents are
/// routed through <see cref="AndroidInputRouter"/> and <see cref="RelaxDesk.Mobile.Media.Input.KeyboardInputEngine"/>.
/// Intercepts physical keys in Pre-IME so arrows, F-keys, and Ctrl/Alt/Win chords
/// bypass local IME composition.
/// </summary>
internal sealed class RemoteImeEditText : EditText
{
    RemoteInputConnection? activeConnection;
    bool suppressFinishComposing;

    public Func<string, long, bool>? TextCommitted { get; set; }
    public Func<string, long, bool>? ComposingTextUpdated { get; set; }
    public Func<long, bool>? ComposingFinished { get; set; }
    public Action<int, int>? DeleteSurrounding { get; set; }
    public Func<KeyEvent, long, bool>? ImeKeyHandler { get; set; }
    public Func<KeyEvent, bool, bool>? PreImeKeyHandler { get; set; }
    public Func<bool>? QueryComposing { get; set; }

    public bool IsComposing => QueryComposing?.Invoke() == true || activeConnection?.HasLocalComposing == true;

    public RemoteImeEditText(Context context) : base(context) { }

    public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs)
    {
        if (outAttrs is not null)
        {
            outAttrs.InputType = InputType;
            outAttrs.ImeOptions = (ImeFlags)ImeOptions | ImeFlags.NoExtractUi | ImeFlags.NoFullscreen;
        }
        activeConnection = new RemoteInputConnection(this);
        return activeConnection;
    }

    public override bool DispatchKeyEventPreIme(KeyEvent? e)
    {
        if (e is not null && PreImeKeyHandler is { } handler && handler(e, IsComposing))
            return true;
        return base.DispatchKeyEventPreIme(e);
    }

    /// <summary>
    /// Clears any local composing span and editor text without emitting FinishComposingText
    /// to the remote host (used after intercepting a composing character as a shortcut chord).
    /// </summary>
    public void ClearComposingBuffer()
    {
        suppressFinishComposing = true;
        try
        {
            activeConnection?.ClearLocalComposing();
            EditableText?.Clear();
            (Context?.GetSystemService(Context.InputMethodService) as InputMethodManager)?.RestartInput(this);
        }
        finally
        {
            suppressFinishComposing = false;
        }
    }

    internal bool HandleCommitText(string value) =>
        !suppressFinishComposing && TextCommitted?.Invoke(value, SystemClock.UptimeMillis()) == true;

    internal bool HandleSetComposingText(string value) =>
        !suppressFinishComposing && ComposingTextUpdated?.Invoke(value, SystemClock.UptimeMillis()) == true;

    internal bool HandleFinishComposingText() =>
        !suppressFinishComposing && ComposingFinished?.Invoke(SystemClock.UptimeMillis()) == true;

    internal void HandleDeleteSurroundingText(int beforeLength, int afterLength)
    {
        if (!suppressFinishComposing)
            DeleteSurrounding?.Invoke(beforeLength, afterLength);
    }

    internal bool HandleImeKeyEvent(KeyEvent e) =>
        !suppressFinishComposing && ImeKeyHandler?.Invoke(e, SystemClock.UptimeMillis()) == true;
}

internal sealed class RemoteInputConnection : BaseInputConnection
{
    readonly RemoteImeEditText target;
    bool hasLocalComposing;

    public bool HasLocalComposing => hasLocalComposing;

    public RemoteInputConnection(RemoteImeEditText target) : base(target, true)
    {
        this.target = target;
    }

    public void ClearLocalComposing()
    {
        hasLocalComposing = false;
    }

    public override bool CommitText(ICharSequence? text, int newCursorPosition)
    {
        string value = text?.ToString() ?? "";
        hasLocalComposing = false;
        target.HandleCommitText(value);
        // Keep the off-screen buffer bounded so long sessions never accumulate megabytes.
        if (Editable is not null && Editable.Length() > 256) Editable.Clear();
        return base.CommitText(text, newCursorPosition);
    }

    public override bool SetComposingText(ICharSequence? text, int newCursorPosition)
    {
        string value = text?.ToString() ?? "";
        bool intercepted = target.HandleSetComposingText(value);
        if (intercepted)
        {
            hasLocalComposing = false;
            return true;
        }
        hasLocalComposing = value.Length > 0;
        return base.SetComposingText(text, newCursorPosition);
    }

    public override bool FinishComposingText()
    {
        hasLocalComposing = false;
        bool result = base.FinishComposingText();
        target.HandleFinishComposingText();
        return result;
    }

    public override bool DeleteSurroundingText(int beforeLength, int afterLength)
    {
        target.HandleDeleteSurroundingText(beforeLength, afterLength);
        return base.DeleteSurroundingText(beforeLength, afterLength);
    }

    public override bool SendKeyEvent(KeyEvent? e)
    {
        if (e is not null && target.HandleImeKeyEvent(e))
            return true;
        return base.SendKeyEvent(e);
    }
}
