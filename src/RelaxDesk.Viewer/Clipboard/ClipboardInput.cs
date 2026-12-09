using RelaxDesk.Core;
namespace RelaxDesk.Viewer;
public sealed partial class ViewerWindow
{
    void DisableClipboard()
    {
        StopFileClipboard();
        if(_sessionPermissions is{} gate)SessionCapabilities.RevokeClipboard(gate);
        _richClipboardSession?.Stop();
    }
}
