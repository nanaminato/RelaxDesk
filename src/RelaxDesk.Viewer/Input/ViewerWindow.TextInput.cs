using RelaxDesk.Core.Input;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private TextInputWindow? _textInput;
    private bool _supportsTextInjectionPolicy;
    private string _selectedTextMode = TextInjectionProtocol.ModeAuto;

    private void OpenTextInput()
    {
        if(_displaySession is not null&&!_displaySession.Ready)return;
        if(!_viewportInputReady||!_inputAuthorized||_inputVersion!=2||_session is null||_session.IsCancellationRequested)return;
        ReleaseHeldInputs();if(_textInput is not null){_textInput.Activate();return;}
        var current=_session;
        bool supportsPolicy = _supportsTextInjectionPolicy;
        var clipboard = _richClipboardSession;
        Func<string, Task<ClipboardWriteResult>>? sendToClipboard = clipboard?.CanWriteText == true
            ? async text =>
            {
                if (!ReferenceEquals(_session, current) || current.IsCancellationRequested ||
                    !ReferenceEquals(_richClipboardSession, clipboard) || !_inputAuthorized ||
                    _sessionPermissions?.Allows(SessionCapabilities.ClipboardText) != true)
                    return ClipboardWriteResult.Rejected;
                var result = await clipboard.WriteTextAsync(text);
                return ReferenceEquals(_session, current) && !current.IsCancellationRequested &&
                    ReferenceEquals(_richClipboardSession, clipboard) ? result : ClipboardWriteResult.Unknown;
            }
            : null;
        var dialog=new TextInputWindow(this, (text, mode) =>
        {
            if(!ReferenceEquals(_session,current)||current.IsCancellationRequested||!_viewportInputReady||!_inputAuthorized||_inputVersion!=2||_displaySession is not null&&!_displaySession.Ready)return false;
            _selectedTextMode = mode;
            long sequence = SendRich(new("text", Text: text, TextMode: supportsPolicy ? mode : null), discardOnBacklog: false);
            if (current.IsCancellationRequested || sequence == 0) return false;
            if (supportsPolicy) _textInput?.ExpectStatus(sequence);
            return true;
        }, supportsPolicy, _selectedTextMode, mode => _selectedTextMode = mode, sendToClipboard);
        _textInput=dialog;dialog.Closed+=(_,_)=>{if(ReferenceEquals(_textInput,dialog))_textInput=null;};dialog.Show();
    }

    private void ShowTextStatus(CancellationTokenSource session, long sequence, string status)
    {
        if (ReferenceEquals(_session, session) && !session.IsCancellationRequested)
            _textInput?.ShowInjectionStatus(sequence, status);
    }

    private void CloseTextInput(){var previous=_textInput;_textInput=null;previous?.Close();}
}
