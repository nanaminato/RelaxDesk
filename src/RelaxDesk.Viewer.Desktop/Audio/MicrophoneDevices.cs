using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Interactivity;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

// Device selection belongs to one approved session. Enumeration never starts capture.
internal sealed class MicrophoneDevices
{
    private readonly MenuFlyout _menu = new();
    private readonly Func<Task<IReadOnlyList<MicrophoneDevice>>> _list;
    private ViewerMicrophone? _owner;
    private int _generation;

    internal Action? SelectionChanged { get; set; }
    internal Button Button { get; } = new() { Content = Strings.Get("Microphone.Devices"), IsVisible = false };

    internal MicrophoneDevices(Func<Task<IReadOnlyList<MicrophoneDevice>>>? list = null)
    {
        _list = list ?? WindowsAudio.ListMicrophonesAsync;
        Button.Flyout = _menu;
        _menu.Opening += async (_, _) => await Refresh();
        _menu.Closed += (_, _) => ++_generation;
    }

    internal void Bind(ViewerMicrophone? owner)
    {
        if (ReferenceEquals(owner, _owner)) return;
        ++_generation;
        _menu.Hide();
        _menu.Items.Clear();
        _owner = owner;
        Button.IsVisible = owner is not null;
    }

    private async Task Refresh()
    {
        int generation = ++_generation;
        _menu.Items.Clear();
        if (_owner is not { } owner) return;
        Add(null, Strings.Get("Microphone.DefaultDevice"));
        IReadOnlyList<MicrophoneDevice> inputs;
        try { inputs = await _list(); }
        catch (Exception)
        {
            if (generation == _generation) Unavailable("Microphone.DevicesUnavailable");
            return;
        }
        if (generation != _generation) return;
        if (owner.DeviceId is not null && !inputs.Any(input => input.Id == owner.DeviceId))
            Unavailable("Microphone.DeviceUnavailable");
        foreach (var input in inputs.OrderBy(input => input.Name, StringComparer.CurrentCultureIgnoreCase))
            Add(input.Id, input.Name);

        void Unavailable(string key) =>
            _menu.Items.Add(new MenuItem { Header = Strings.Get(key), IsEnabled = false });

        void Add(string? id, string name)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = name },
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = id == owner.DeviceId
            };
            TextOptions.SetTextRenderingMode(item, TextRenderingMode.Antialias);
            item.Click += (_, _) =>
            {
                if (generation != _generation || !ReferenceEquals(owner, _owner)) return;
                owner.Select(id);
                SelectionChanged?.Invoke();
            };
            _menu.Items.Add(item);
        }
    }

    internal static async Task Verify()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<MicrophoneDevice>>();
        var picker = new MicrophoneDevices(() => pending.Task);
        var first = new ViewerMicrophone();
        var next = new ViewerMicrophone();
        picker.Bind(first);
        var late = picker.Refresh();
        picker.Bind(next);
        pending.SetResult([new("old", "Removed")]);
        await late;
        if (picker._menu.Items.Count != 0) throw new IOException("Stale endpoint list");
        pending = new();
        pending.SetResult([new("usb", "USB_1")]);
        await picker.Refresh();
        var device = (MenuItem)picker._menu.Items[1]!;
        Click(device);
        if (next.DeviceId != "usb" || next.Lifetime is not null) throw new IOException("Unexpected capture state");
        pending = new();
        pending.SetResult([]);
        await picker.Refresh();
        if (picker._menu.Items[1] is not MenuItem { IsEnabled: false } || next.DeviceId != "usb")
            throw new IOException("Disconnected microphone silently replaced");
        Click((MenuItem)picker._menu.Items[0]!);
        Click(device);
        if (next.DeviceId is not null) throw new IOException("Stale endpoint selected");
        pending = new();
        pending.SetException(new UnauthorizedAccessException());
        await picker.Refresh();
        if (picker._menu.Items[1] is not MenuItem { IsEnabled: false }) throw new IOException("Enumeration failure hidden");
        picker.Bind(null);
        if (picker.Button.IsVisible || picker._menu.Items.Count != 0) throw new IOException("Retained microphone list");
        Console.WriteLine("PASS Avalonia microphone selection, removal, stale enumeration and denial without capture");

        static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }
}
