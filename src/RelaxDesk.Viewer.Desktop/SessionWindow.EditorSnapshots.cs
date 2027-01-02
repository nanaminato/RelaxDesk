using Avalonia;
using Avalonia.Controls;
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

            void Render(SessionWindow window, string name)
            {
                var content = (Control)window.Content!;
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
