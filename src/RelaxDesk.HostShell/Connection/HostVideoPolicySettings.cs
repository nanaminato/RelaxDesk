using RelaxDesk.SharedUI;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private void ConfigureVideoPolicy(HostVideoPolicyStore store)
    {
        foreach (int height in new[] { 720, 1080, 1440, 2160 })
            maximumVideoHeight.Items.Add(new ComboBoxItem { Tag = height, Content = $"{height}p" });
        maximumVideoHeight.SelectedIndex = 0;

        try
        {
            var policy = store.Load();
            maximumVideoFrameRate.Text = policy.MaximumFramesPerSecond?.ToString(CultureInfo.InvariantCulture) ?? "";
            maximumVideoBitrate.Text = policy.MaximumBitrate?.ToString(CultureInfo.InvariantCulture) ?? "";
            if (policy.MaximumHeight is int height) maximumVideoHeight.SelectedValue = height;
            forceSoftwareVideoEncoder.IsChecked = policy.ForceSoftwareEncoder;
            allowH264444.IsChecked = policy.AllowH264444;
            allowRgbLossless.IsChecked = policy.AllowRgbLossless;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            LocalizedText.Bind(videoPolicyNotice, "Text", "Host.VideoPolicyLoadFailed");
        }

        saveVideoPolicy.Click += (_, _) =>
        {
            try
            {
                var policy = new VideoPolicy(
                    ParseVideoLimit(maximumVideoFrameRate.Text),
                    ParseVideoLimit(maximumVideoBitrate.Text),
                    maximumVideoHeight.SelectedValue is int height ? height : null,
                    ForceSoftwareEncoder: forceSoftwareVideoEncoder.IsChecked == true,
                    AllowH264444: allowH264444.IsChecked == true,
                    AllowRgbLossless: allowRgbLossless.IsChecked == true);
                store.Save(policy);
                LocalizedText.Bind(videoPolicyNotice, "Text", "Host.VideoPolicySaved");
            }
            catch (InvalidDataException)
            {
                LocalizedText.Bind(videoPolicyNotice, "Text", "Host.VideoPolicyInvalid");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LocalizedText.Bind(videoPolicyNotice, "Text", "Host.VideoPolicySaveFailed");
            }
        };
    }

    private static int? ParseVideoLimit(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new InvalidDataException("Invalid numeric video limit");
        return value;
    }
}
