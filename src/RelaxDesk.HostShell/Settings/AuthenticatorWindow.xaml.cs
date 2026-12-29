using System.Windows;
using System.Windows.Media;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Settings;

internal sealed partial class AuthenticatorWindow : Window
{
    internal AuthenticatorWindow(ImageSource qrCode, string setupKey)
    {
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this, roundCorners: true);
        FluentMotion.AttachDialogEntrance(this);
        MaxHeight = SystemParameters.WorkArea.Height;
        QrCode.Source = qrCode;
        SetupKey.Text = setupKey;
    }

    internal void ShowSaveError()
    {
        ErrorPanel.Visibility = Visibility.Visible;
        Code.Clear();
        Code.Focus();
    }
}
