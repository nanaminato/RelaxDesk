using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Viewer.Input;

internal sealed partial class TextInputWindow : Window
{
    private readonly Func<string,bool> _send;
    private bool _composing,_closed;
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

    private void Refresh()=>Submit.IsEnabled=!_closed&&!_composing&&InputProtocol.TextValid(Editor.Text);
}
