using Android.Content;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Java.Lang;

namespace RelaxDesk.Mobile;

/// <summary>
/// Off-screen editor that keeps the local IME connected while text commits,
/// backspaces and Enter are forwarded to the remote desktop.
/// </summary>
internal sealed class RemoteImeEditText : EditText
{
    public Action<string>? TextCommitted { get; set; }
    public Action? Backspace { get; set; }
    public Action? Enter { get; set; }

    public RemoteImeEditText(Context context) : base(context) { }

    public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs)
    {
        _ = outAttrs;
        return new RemoteInputConnection(this, TextCommitted, Backspace, Enter);
    }
}

internal sealed class RemoteInputConnection : BaseInputConnection
{
    readonly Action<string>? textCommitted;
    readonly Action? backspace;
    readonly Action? enter;
    string composing = "";

    public RemoteInputConnection(RemoteImeEditText target, Action<string>? textCommitted, Action? backspace, Action? enter)
        : base(target, true)
    {
        this.textCommitted = textCommitted;
        this.backspace = backspace;
        this.enter = enter;
    }

    public override bool CommitText(ICharSequence? text, int newCursorPosition)
    {
        string value = text?.ToString() ?? "";
        composing = "";
        if (value.Length > 0) textCommitted?.Invoke(value);
        return base.CommitText(text, newCursorPosition);
    }

    public override bool SetComposingText(ICharSequence? text, int newCursorPosition)
    {
        composing = text?.ToString() ?? "";
        return base.SetComposingText(text, newCursorPosition);
    }

    public override bool FinishComposingText()
    {
        string value = composing;
        composing = "";
        bool result = base.FinishComposingText();
        if (value.Length > 0) textCommitted?.Invoke(value);
        return result;
    }

    public override bool DeleteSurroundingText(int beforeLength, int afterLength)
    {
        for (int i = 0; i < beforeLength; i++) backspace?.Invoke();
        for (int i = 0; i < afterLength; i++) backspace?.Invoke();
        return base.DeleteSurroundingText(beforeLength, afterLength);
    }

    public override bool SendKeyEvent(KeyEvent? e)
    {
        if (e is not null)
        {
            if (e.KeyCode == Keycode.Enter)
            {
                if (e.Action == KeyEventActions.Down) enter?.Invoke();
                return true;
            }
            if (e.KeyCode is Keycode.Del or Keycode.ForwardDel)
            {
                if (e.Action == KeyEventActions.Down) backspace?.Invoke();
                return true;
            }
        }
        return base.SendKeyEvent(e);
    }

}
