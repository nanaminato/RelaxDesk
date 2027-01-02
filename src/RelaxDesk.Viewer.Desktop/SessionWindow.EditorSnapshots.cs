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
            manager.OpenDevice(null, true, draft);
            var editor = manager._sessions[Guid.Empty];
            for (int index = 0; index < 3; index++)
            {
                editor._editorTabs.SelectedIndex = index;
                await Task.Delay(300);
                var content = (Control)editor.Content!;
                var size = PixelSize.FromSize(content.Bounds.Size, 1);
                using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(content);
                using var file = File.Open(Path.Combine(output.FullName, $"editor-{index}.png"), FileMode.CreateNew);
                bitmap.Save(file, new PngBitmapEncoderOptions());
                Console.WriteLine($"Rendered editor tab {index} at {size}");
            }
            editor.Close();
        }
        finally
        {
            manager.Close();
            root.Delete(true);
        }
    }
}
