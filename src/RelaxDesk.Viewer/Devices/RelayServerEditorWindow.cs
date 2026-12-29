using System.Windows;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.SharedUI;

namespace RelaxDesk.Viewer.Devices;

/// <summary>Modal editor for one Relay server, or for adding a new server.</summary>
internal sealed class RelayServerEditorWindow : Window
{
    internal RelayServersView View { get; }

    internal RelayServerEditorWindow(Window owner, List<DeviceDirectorySettings> servers, DeviceDirectorySettings? server, bool add,
        Func<DeviceDirectorySettings, Task> rememberServer,
        Func<DeviceDirectorySettings, Task<bool>>? forgetServer,
        Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>> accessStatus,
        Dictionary<(Uri Origin, Guid Id), ViewerAccessState?> observed,
        Dictionary<(Uri Origin, Guid Id), (ViewerAccessState State, DateTimeOffset At)> confirmed)
    {
        Owner = owner;
        Icon = owner.Icon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        System.Windows.Media.TextOptions.SetTextFormattingMode(this, System.Windows.Media.TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "AppBackground");
        SetResourceReference(ForegroundProperty, "ControlText");
        DesktopAppearance.ApplyWindowChrome(this, roundCorners: true);
        FluentMotion.AttachDialogEntrance(this);
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        LocalizedText.Bind(this, nameof(Title), "Directory.ServerManagerTitle");
        View = new RelayServersView(servers, rememberServer, forgetServer, accessStatus, Close,
            editorMode: true, sharedServers: servers, sharedObserved: observed, sharedConfirmed: confirmed);
        View.BeginEditor(server, add);
        Content = View;
        Activated += (_, _) => View.RefreshAfterActivation();
        Closed += (_, _) => View.CancelOperations();
    }
}
