using RelaxDesk.Core.Input;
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
        Func<string, bool>? sendToClipboard = _sessionPermissions?.Allows(SessionCapabilities.ClipboardText) == true
            ? text =>
            {
                if (!ReferenceEquals(_session, current) || current.IsCancellationRequested ||
                    _sessionPermissions?.Allows(SessionCapabilities.ClipboardText) != true)
                    return false;
                try { System.Windows.Clipboard.SetText(text); return true; }
                catch (System.Runtime.InteropServices.ExternalException) { return false; }
            }
            : null;
        var dialog=new TextInputWindow(this, (text, mode) =>
        {
            if(!ReferenceEquals(_session,current)||current.IsCancellationRequested||!_viewportInputReady||!_inputAuthorized||_inputVersion!=2||_displaySession is not null&&!_displaySession.Ready)return false;
            _selectedTextMode = mode;
            SendRich(new("text", Text: text, TextMode: supportsPolicy ? mode : null));
            return !current.IsCancellationRequested;
        }, supportsPolicy, _selectedTextMode, mode => _selectedTextMode = mode, sendToClipboard);
        _textInput=dialog;dialog.Closed+=(_,_)=>{if(ReferenceEquals(_textInput,dialog))_textInput=null;};dialog.Show();
    }

    private void CloseTextInput(){var previous=_textInput;_textInput=null;_supportsTextInjectionPolicy=false;previous?.Close();}
}
