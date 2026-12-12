using Android.Content;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

internal static class VideoTransportPreference
{
    const string Key = "video_transport";

    public static NetworkMode Read(Context context)
    {
        using var prefs = context.GetSharedPreferences("relaxdesk_video_v1", FileCreationMode.Private);
        return prefs?.GetString(Key, "") switch
        {
            "udp" => NetworkMode.Udp,
            "tcp" => NetworkMode.Tcp,
            _ => NetworkMode.Auto
        };
    }

    public static void Write(Context context, NetworkMode mode)
    {
        using var prefs = context.GetSharedPreferences("relaxdesk_video_v1", FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutString(Key, mode switch { NetworkMode.Udp => "udp", NetworkMode.Tcp => "tcp", _ => "auto" });
        editor?.Apply();
    }
}
