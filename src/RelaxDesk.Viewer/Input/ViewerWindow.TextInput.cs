using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private TextInputWindow? _textInput;

    private void OpenTextInput()
    {
        if(_displaySession is not null&&!_displaySession.Ready)return;
        if(!_viewportInputReady||!_inputAuthorized||_inputVersion!=2||_session is null||_session.IsCancellationRequested)return;
        ReleaseHeldInputs();if(_textInput is not null){_textInput.Activate();return;}
        var current=_session;
        var dialog=new TextInputWindow(this,text=>
        {
            if(!ReferenceEquals(_session,current)||current.IsCancellationRequested||!_viewportInputReady||!_inputAuthorized||_inputVersion!=2||_displaySession is not null&&!_displaySession.Ready)return false;
            SendRich(new("text",Text:text));return !current.IsCancellationRequested;
        });
        _textInput=dialog;dialog.Closed+=(_,_)=>{if(ReferenceEquals(_textInput,dialog))_textInput=null;};dialog.Show();
    }

    private void CloseTextInput(){var previous=_textInput;_textInput=null;previous?.Close();}
}
