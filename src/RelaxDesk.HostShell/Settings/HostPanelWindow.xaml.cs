using System.Windows;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Settings;

internal sealed partial class HostPanelWindow : Window
{
    internal HostPanelWindow(Window owner, string title, UIElement body)
    {
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this, roundCorners: true);
        FluentMotion.AttachDialogEntrance(this);
        if (owner.WindowState == WindowState.Minimized)
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        else
            Owner = owner;
        Title = title;
        SetResourceReference(BackgroundProperty, "AppBackground");
        SetResourceReference(ForegroundProperty, "ControlText");
        FontSize = owner.FontSize;
        FontFamily = owner.FontFamily;
        PanelScroll.Content = body;
        Closed += (_, _) => PanelScroll.Content = null;
    }
}
