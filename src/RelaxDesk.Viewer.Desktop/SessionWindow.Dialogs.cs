using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private Button? ResolutionOptions(DisplaySessionInfo state, DesktopAttempt attempt, DisplayWindows windows)
    {
        if (state.Resolution is not { } menu || HostResolutionMenu.Target(state) is not { } target) return null;
        var current = new DesktopSize(target.Bounds.Width, target.Bounds.Height);
        var options = new MenuFlyout();
        foreach (var mode in menu.Modes)
        {
            var item = new MenuItem
            {
                Header = mode == menu.Original ? Strings.Format("Viewer.RestoreResolution", mode) : mode.ToString()
            };
            item.Click += async (_, _) =>
            {
                if (_current != attempt || !attempt.InputReady || !attempt.IsPresented(state.Generation) ||
                    windows.Count != 0) return;
                _sessionMenu.Hide();
                string message = Strings.Format("Viewer.ConfirmResolution", target.Id, current, mode);
                if (!await ResolutionDialog(this, message, attempt.Token)) return;
                if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                if (windows.Count != 0 || !attempt.ChangeResolution(state.Generation, mode))
                    await ResolutionDialog(this, null, attempt.Token);
            };
            options.Items.Add(item);
        }
        return SessionItem(new Button
        {
            Content = $"{Strings.Get("Viewer.HostResolution")} · {current}",
            Flyout = options
        }, "");
    }

    internal static async Task<bool> ResolutionDialog(Window owner, string? confirmation, CancellationToken token)
    {
        if (!owner.IsVisible || token.IsCancellationRequested) return false;
        var dialog = new ConfirmDialog(
            Strings.Get("Viewer.HostResolution"),
            confirmation ?? Strings.Get("Viewer.ResolutionFailed"),
            null,
            Strings.Get(confirmation is null ? "Common.Close" : "Admission.Cancel"),
            confirmation is null ? null : Strings.Get("Ui.SessionToolbar.Text228"), defaultToCancel: true);
        return await dialog.ShowAsync(owner, token) && confirmation is not null;
    }

    private Task<bool> ConfirmTakeover(DesktopAttempt attempt, bool rdp, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_current != attempt || attempt.Token.IsCancellationRequested || ct.IsCancellationRequested) return false;
            var warning = rdp ? Strings.Get("Desktop.RdpWarning") : Strings.Get("Desktop.ViewerWarning");
            return await Prompt(Strings.Get("Desktop.Takeover"), warning, null, ct, Strings.Get("Desktop.ConfirmTakeover")) &&
                _current == attempt && !attempt.Token.IsCancellationRequested;
        });

    private async Task<bool> Confirm(string pin, CancellationToken ct) =>
        await Prompt(Strings.Get("Desktop.VerifyPin"), pin, null, ct);


    private async Task<TotpAnswer?> Totp(CancellationToken ct, bool persistent)
    {
        var code = new TextBox { MaxLength = 6, PasswordChar = '●' };
        var remember = new CheckBox { Content = Strings.Get("Desktop.RememberOtp"), IsVisible = persistent };
        var form = new StackPanel { Spacing = 8, Children = { code, remember } };
        var dialog = new ConfirmDialog(
            Strings.Get("Desktop.Otp"),
            Strings.Get("Admission.EnterTotp"),
            form,
            Strings.Get("Common.Cancel"),
            Strings.Get("Desktop.Verify"),
            validate: () =>
            {
                if (TotpExchange.IsCode(code.Text ?? "")) return null;
                code.Focus();
                return Strings.Get("Admission.TotpRejected");
            },
            onOpened: () => code.Focus());
        return await dialog.ShowAsync(this, ct)
            ? new(code.Text ?? "", persistent && remember.IsChecked == true) : null;
    }

    private async Task<bool> Prompt(string title, string text, Control? field, CancellationToken ct, string? accept = null, Window? owner = null)
    {
        var dialog = new ConfirmDialog(
            title,
            text,
            field,
            Strings.Get("Common.Cancel"),
            accept ?? (field is null ? Strings.Get("Desktop.ConfirmPin") : Strings.Get("Desktop.Verify")));
        return await dialog.ShowAsync(owner ?? this, ct);
    }
}
