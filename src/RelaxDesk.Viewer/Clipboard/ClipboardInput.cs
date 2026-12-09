using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Viewer.Connection;
public sealed partial class ViewerWindow
{
    private void DisableClipboard()
    {
        StopFileClipboard();
        if(_sessionPermissions is{} gate)SessionCapabilities.RevokeClipboard(gate);
        _richClipboardSession?.Stop();
    }
}
