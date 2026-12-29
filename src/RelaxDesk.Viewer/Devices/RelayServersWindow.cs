using System.Windows;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.SharedUI;

namespace RelaxDesk.Viewer.Devices;

/// <summary>Modal host for callers that manage Relay servers outside the Settings page.</summary>
internal sealed class RelayServersWindow : Window
{
    internal RelayServersView View { get; }

    internal RelayServersWindow(Window owner, IEnumerable<DeviceDirectorySettings> servers,
        Func<DeviceDirectorySettings, Task> rememberServer,
        Func<DeviceDirectorySettings, Task<bool>>? forgetServer = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>>? accessStatus = null)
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
        View = new RelayServersView(servers, rememberServer, forgetServer, accessStatus, Close, useEditorDialogs: true);
        Content = View;
        Activated += (_, _) => View.RefreshAfterActivation();
        Closed += (_, _) => View.CancelOperations();
    }
}
