using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    // Only render a synthetic draft. Never screenshot the desktop or the user's library.
    internal static async Task RenderEditor(string directory)
    {
        var output = Directory.CreateDirectory(directory);
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Editor-");
        var manager = new SessionWindow(null, new DesktopLibrary(root.FullName), manager: true) { AutomaticPresence = false };
        try
        {
            manager.Show();
            var relay = new DeviceDirectorySettings(new Uri("https://relay.example.org"),
                Guid.Parse("11111111-2222-3333-4444-555555555555")) { DisplayName = "Office Relay" };
            var prefs = ViewerPreferences.OfficeDefaults with
            {
                ExperiencePreset = VideoExperiencePreset.Custom, FramesPerSecond = 60, Bitrate = 8_000_000,
                HybridTextRefinement = false, AutomaticVideoQuality = false, AdaptiveVideoReorder = false, PredictionParityBudgetPercent = 0
            };
            var draft = new SavedComputer(Guid.NewGuid(), "Office", null,
                new DeviceRelayTarget(relay, "123456789", new string('A', 64)), "viewer", prefs, null, false, DateTimeOffset.UtcNow);
            manager.OpenDevice(null);
            var empty = manager._sessions[Guid.Empty];
            await Task.Delay(300);
            Render(empty, "editor-add.png");
            empty.Width = 1100;
            await Task.Delay(350);
            Render(empty, "editor-wide.png");
            empty.Close();
            manager.OpenDevice(null, true, draft);
            var editor = manager._sessions[Guid.Empty];
            for (int index = 0; index < 3; index++)
            {
                editor._editorTabs.SelectedIndex = index;
                await Task.Delay(300);
                Render(editor, $"editor-{index}.png");
            }
            editor._editorTabs.SelectedIndex = 0;
            editor._routes.IsExpanded = true;
            editor._aliasPanel.IsVisible = true;
            editor.RefreshAliases();
            await Task.Delay(350);
            editor._aliasPanel.BringIntoView();
            await Task.Delay(250);
            Render(editor, "editor-routes.png");
            editor._aliases.Add(new DeviceRelayTarget(relay, "987654321", new string('A', 64)));
            editor.RefreshAliases();
            await Task.Delay(180);
            editor._aliasPanel.BringIntoView();
            await Task.Delay(250);
            Render(editor, "editor-alias.png");
            editor.Close();

            manager._library.SaveProfile(null, new SavedComputer(Guid.NewGuid(), "Office PC",
                new("127.0.0.1", 48200), null, "viewer", prefs, null, false, DateTimeOffset.UtcNow));
            manager.RefreshDevices();
            await Task.Delay(300);
            var tile = (Grid)manager._devices.Children[0];
            var more = (Button)tile.Children[1];
            var badge = manager._badges.Single().Value;
            using var thumbnail = new RenderTargetBitmap(new PixelSize(320, 240));
            var art = new Border { Background = new LinearGradientBrush { EndPoint = RelativePoint.BottomRight,
                GradientStops = { new(Colors.Teal, 0), new(Colors.MidnightBlue, 1) } } };
            art.Measure(new Size(320, 240));
            art.Arrange(new Rect(0, 0, 320, 240));
            thumbnail.Render(art);
            badge.Preview!.Source = thumbnail;
            badge.Caption.Text = Label("CardOnline");
            badge.Dot.Fill = Brushes.LightGreen;
            await Task.Delay(120);
            RenderControl(tile, "device-card.png");
            more.Flyout!.ShowAt(more);
            await Task.Delay(300);
            var menu = (MenuFlyout)more.Flyout;
            var first = (MenuItem)menu.Items[0]!;
            RenderControl(first.FindAncestorOfType<MenuFlyoutPresenter>()!, "device-menu.png");
            menu.Hide();
            await Task.Delay(200);
            more.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.F10, KeyModifiers = KeyModifiers.Shift });
            await Task.Delay(240);
            if (!menu.IsOpen || !first.IsFocused || more.Bounds.Size != new Size(32, 30))
                throw new IOException("Device menu button or keyboard focus mismatch");
            RenderControl(first.FindAncestorOfType<MenuFlyoutPresenter>()!, "device-keyboard.png");
            menu.Hide();

            relay = relay with { DisplayName = null };
            manager._library.RememberDirectory(relay);
            var settingsButton = manager.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Content is StackPanel panel && panel.Children.OfType<TextBlock>().Any(label => label.Text == Label("Settings")));
            void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Click(settingsButton);
            await Task.Delay(120);
            Click(manager.GetVisualDescendants().OfType<Button>().Single(button =>
                Equals(button.Content, RelaxDesk.Core.Localization.Strings.Get("Directory.ManageServers"))));
            await Task.Delay(200);
            Render(manager, "relay-list.png");
            foreach (var mode in new[] { "add", "details", "inactive", "picker" })
            {
                bool picker = mode == "picker";
                var dialog = new RelayEditor(manager._library, picker, picker ? draft.Relay : null,
                    (_, _, _, _, _) => Task.FromResult(false))
                {
                    ManageServers = manager.ManageRelayServers,
                    QueryAccess = (_, _) => Task.FromResult(mode == "inactive" ? ViewerAccessState.Inactive : ViewerAccessState.Active)
                };
                if (!picker) dialog.Manage(mode == "add" ? null : relay);
                dialog.Show(manager);
                await Task.Delay(260);
                RenderControl((Control)dialog.Content!, $"relay-{mode}.png");
                if (picker)
                {
                    Click(dialog.GetVisualDescendants().OfType<Button>().Single(button =>
                        Equals(button.Content, RelaxDesk.Core.Localization.Strings.Get("Directory.ManageServers"))));
                    await Task.Delay(200);
                    var servers = dialog.OwnedWindows.Single();
                    RenderControl((Control)servers.Content!, "relay-manager.png");
                    Click(servers.GetVisualDescendants().OfType<Button>().Single(button =>
                        Equals(button.Content, RelaxDesk.Core.Localization.Strings.Get("Directory.AddServer"))));
                    await Task.Delay(150);
                    servers.OwnedWindows.OfType<RelayEditor>().Single().Close();
                    await Task.Delay(100);
                    servers.Close();
                    await Task.Delay(100);
                    if (!dialog.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text == draft.Relay!.DeviceId))
                        throw new IOException("The server manager discarded the pending device ID");
                }
                dialog.Close();
            }

            var certificate = ConfirmDialog.ForRelay(RelaxDesk.Core.Localization.Strings.Get("Directory.CertificateTitle"),
                RelaxDesk.Core.Localization.Strings.Format("Directory.CertificatePrompt", relay.Origin.AbsoluteUri,
                    new string('A', 64), "2027/1/1", "2028/1/1"), "OK", manager._palette);
            certificate.Show(manager);
            await Task.Delay(160);
            RenderControl((Control)certificate.Content!, "relay-certificate.png");
            certificate.Close();

            void Render(SessionWindow window, string name) => RenderControl((Control)window.Content!, name);

            void RenderControl(Control content, string name)
            {
                var size = PixelSize.FromSize(content.Bounds.Size, 1);
                using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(content);
                using var file = File.Open(Path.Combine(output.FullName, name), FileMode.CreateNew);
                bitmap.Save(file, new PngBitmapEncoderOptions());
                Console.WriteLine($"Rendered {name} at {size}");
            }
        }
        finally
        {
            manager.Close();
            root.Delete(true);
        }
    }
}
