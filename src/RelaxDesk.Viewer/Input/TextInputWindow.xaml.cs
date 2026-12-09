using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

internal sealed partial class TextInputWindow : Window
{
    readonly Func<string,bool> _send;
    bool _composing,_closed;
    internal bool Composing=>_composing;
    public TextInputWindow(Window owner,Func<string,bool> send)
    {
        this._send = send;
        InitializeComponent();
        Owner = owner;
        InputMethod.SetIsInputMethodEnabled(Editor,true);
        TextCompositionManager.AddPreviewTextInputStartHandler(Editor,(_,_)=>{_composing=true;Refresh();});
        TextCompositionManager.AddPreviewTextInputUpdateHandler(Editor,(_,_)=>{_composing=true;Refresh();});
        TextCompositionManager.AddPreviewTextInputHandler(Editor,(_,_)=>{_composing=false;Dispatcher.BeginInvoke(Refresh);});
        Editor.TextChanged+=(_,_)=>Refresh();
        Submit.Click+=(_,_)=>
        {
            if(_closed||_composing||!InputProtocol.TextValid(Editor.Text))return;
            string committed=Editor.Text;Editor.Clear();Refresh();
            if(!send(committed))LocalizedText.Bind(hint,"Text","Ui.TextInputWindow.Text090");
            Editor.Focus();
        };
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape&&!_composing){Close();e.Handled=true;}};
        Loaded+=(_,_)=>Editor.Focus();
        Closed+=(_,_)=>{_closed=true;Editor.Clear();};
    }
    void Refresh()=>Submit.IsEnabled=!_closed&&!_composing&&InputProtocol.TextValid(Editor.Text);
}

public sealed partial class ViewerWindow
{
    TextInputWindow? _textInput;
    void OpenTextInput()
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
    void CloseTextInput(){var previous=_textInput;_textInput=null;previous?.Close();}
}
