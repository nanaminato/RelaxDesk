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
