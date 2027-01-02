using Avalonia.Input;
using RelaxDesk.Windows.Clipboard;
using Phase = RelaxDesk.Windows.Clipboard.ClipboardPasteProgress.Phase;
using RelaxDesk.Core.Localization;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static async Task VerifyLogging(SessionWindow manager, DesktopLibrary library)
    {
        void NavigateTo(Page page)
        {
            var button = manager.GetVisualDescendants().OfType<Button>().Single(item =>
                Equals(ToolTip.GetTip(item), Label(page.ToString())));
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
        await Task.Delay(120);
        NavigateTo(Page.Settings);
        await Task.Delay(120);
        var card = manager._logging.GetVisualAncestors().OfType<Border>().First(item => item.MaxWidth == 540);
        if (!manager._logging.IsEffectivelyVisible || Math.Abs(card.Bounds.Width - 540) > 1 ||
            manager._clipboardLimit.Bounds.Y <= manager._logging.Bounds.Y)
            throw new IOException("Incorrect settings layout");
        manager.Width = 540;
        await Task.Delay(180);
        if (card.Bounds.Width >= 540 || manager._logging.Bounds.Width < 250 ||
            manager._logging.Bounds.Width > card.Bounds.Width - 39)
            throw new IOException("Incorrect narrow settings layout");
        manager.Width = 1060;
        await Task.Delay(120);
        NavigateTo(Page.All);
        await using (var log = new DesktopSessionLog(library))
        {
            if (manager._logging.SelectedIndex != 0) throw new IOException("Logging enabled by default");
            log.Record(SessionEvent.Connecting);
            manager._logging.SelectedIndex = 1;
            log.Record(SessionEvent.Failed, new IOException("private-token"));
            log.Frames(10, 9, 1, 0);
            manager._logging.SelectedIndex = 2;
            log.Frames(20, 19, 2, 1);
            manager._logging.SelectedIndex = 0;
            log.Record(SessionEvent.Finished);
        }
        var lines = await File.ReadAllLinesAsync(library.LogPath);
        if (library.Logging.Enabled || lines.Length != 2 || !lines[0].Contains("error_type=IOException") ||
            lines.Any(line => line.Contains("private-token")) || !lines[1].Contains("received=20 submitted=19"))
            throw new IOException("Unexpected diagnostic data");
        Console.WriteLine("PASS isolated diagnostic levels, session counters and exception privacy");
    }

    private static async Task VerifyFailedConnection(SessionWindow manager, DesktopLibrary library)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var pin = new string('B', 64);
        var saved = library.Remember(new("127.0.0.1", port), "viewer", pin, null);
        var sample = DesktopLibraryContracts.WallpaperSample();
        library.SetWallpapers(true);
        if (!library.SaveWallpaper(saved.Id, pin, sample, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample))))
            throw new IOException("Unable to stage test preview");
        manager._managerPage = Page.All;
        manager._search.Text = "";
        manager.RefreshDevices();
        manager.OpenDevice(saved);
        async Task CancelPendingLogin(bool fromMenu = false)
        {
            var child = manager._sessions[saved.Id];
            child._network.SelectedIndex = 1;
            child._startFull.IsChecked = true;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await peer.GetStream().ReadExactlyAsync(new byte[5], timeout.Token);
            await Task.Delay(150, timeout.Token);
            var controls = child.GetVisualDescendants().ToArray();
            var cancel = controls.OfType<Button>().Single(button => button.IsEffectivelyVisible);
            var ring = controls.OfType<Avalonia.Controls.Shapes.Arc>().Single();
            var rotation = (Avalonia.Media.RotateTransform)ring.RenderTransform!;
            var text = controls.OfType<TextBlock>().Select(item => item.Text).ToArray();
            if (child.WindowState == WindowState.FullScreen || child._toolbarActive ||
                child._video.Surface.Handle != 0 || child._current?.InputReady != false ||
                !cancel.IsCancel || !Equals(cancel.Content, Strings.Get("Common.Cancel")) ||
                !text.Contains(saved.Name) || !text.Contains(saved.Endpoint!.ToString()) || !text.Contains(child._status.Text) ||
                !controls.OfType<ProgressBar>().Any(bar => bar.IsEffectivelyVisible && bar.IsIndeterminate))
                throw new IOException("Incorrect pending login card or early remote controls");
            while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
            var initial = rotation.Angle;
            await Task.Delay(120, timeout.Token);
            if (rotation.Angle == initial) throw new IOException("Connection indicator did not animate");
            if (fromMenu)
            {
                var card = manager._devices.Children.Cast<Grid>().Select(grid => (Button)grid.Children[0])
                    .Single(button => button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == saved.Name));
                var menu = (MenuFlyout)card.ContextFlyout!;
                menu.ShowAt(card);
                await Task.Delay(100, timeout.Token);
                if (menu.Items[1] is not MenuItem { IsVisible: true } stop || !Equals(stop.Header, Strings.Get("Viewer.CancelConnection")))
                    throw new IOException("Missing manager cancel action");
                ((MenuItem)menu.Items[2]!).RaiseEvent(new(MenuItem.ClickEvent));
                menu.Hide();
                await Task.Delay(120, timeout.Token);
                var editor = manager._sessions[Guid.Empty];
                if (editor.Owner != manager || editor._computerName.Text != saved.Name ||
                    editor._host.Text != saved.Endpoint!.Address || editor._port.Text != port.ToString() ||
                    !string.IsNullOrEmpty(editor._password.Text) || manager._sessions[saved.Id] != child)
                    throw new IOException("Editing a pending device replaced its session or copied a password");
                editor._computerName.Text = "Unsaved";
                editor.Close();
                if (manager._sessions.ContainsKey(Guid.Empty) || child._lifetime is null || !child.IsVisible ||
                    library.Load().Single(item => item.Id == saved.Id).Name != saved.Name)
                    throw new IOException("Cancelling the editor disturbed the pending session");
                manager.OpenDevice(saved, true);
                editor = manager._sessions[Guid.Empty];
                editor._connect.RaiseEvent(new(Button.ClickEvent));
                while (editor.IsVisible) await Task.Delay(25, timeout.Token);
                if (manager._sessions[saved.Id] != child || child._lifetime is null || listener.Pending())
                    throw new IOException("Save and connect duplicated an active session");
                Console.WriteLine("PASS concurrent device editor cancel and save/connect without replacing TLS session");
                stop.RaiseEvent(new(MenuItem.ClickEvent));
            }
            else cancel.RaiseEvent(new(Button.ClickEvent));
            while (child.IsVisible) await Task.Delay(25, timeout.Token);
            var stopped = rotation.Angle;
            await Task.Delay(120, timeout.Token);
            if (rotation.Angle != stopped || child._images.Count != 0 || manager._sessions.ContainsKey(saved.Id) || child._lifetime is not null ||
                child._current is not null || child._connectionFailed)
                throw new IOException("Cancel retained a login, animation or failure window");
            Console.WriteLine("PASS pending card, delayed fullscreen and video, cancel and animation teardown");
        }
        await CancelPendingLogin();
        manager.OpenDevice(saved);
        await CancelPendingLogin(true);
        manager.OpenDevice(saved);
        async Task Fail(string action)
        {
            var child = manager._sessions[saved.Id];
            child._network.SelectedIndex = 1;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            Image previous;
            using (var peer = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                await peer.GetStream().ReadExactlyAsync(new byte[5], timeout.Token);
                while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
                previous = child._images.Single().Target;
            }
            while (!child._connectionFailed) await Task.Delay(25, timeout.Token);
            await Task.Delay(100, timeout.Token);
            while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
            if (previous.Source is not null || child._images.Single().Target.Source is null)
                throw new IOException("Failure card retained the previous preview or lost its own");
            var controls = child.GetVisualDescendants().OfType<Button>().ToArray();
            if (child._current is not null || child._lifetime is not null || child._video.Surface.Handle != 0 ||
                manager._badges.Single(pair => pair.Key.Id == saved.Id).Value.Caption.Text != Label("Failed") ||
                !child.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == child._status.Text) ||
                !new[] { "Retry", "Edit", "Close" }.All(key => controls.Any(button => Equals(button.Content, Label(key)))))
                throw new IOException("Missing failed connection feedback or retained session");
            if (action == "Retry") library.UpdateLabel(saved, "Updated fixture", false);
            if (action == "Forget") library.Forget(saved);
            controls.Single(button => Equals(button.Content, Label(action == "Forget" ? "Retry" : action)))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (child.IsVisible || child._images.Count != 0) throw new IOException("Old failure window retained");
        }
        await Fail("Retry");
        saved = library.Load().Single(item => item.Id == saved.Id);
        if (manager._sessions[saved.Id]._selectedLogin?.Name != "Updated fixture")
            throw new IOException("Retry reused stale profile");
        await Fail("Edit");
        var editor = manager._sessions[saved.Id];
        if (!editor._editing || editor.Owner != manager) throw new IOException("Missing failure editor");
        editor.Close();
        manager.OpenDevice(saved);
        await Fail("Close");
        manager.OpenDevice(saved);
        await Fail("Forget");
        if (manager._sessions.ContainsKey(saved.Id) || listener.Pending())
            throw new IOException("Retry recreated a removed profile");
        Console.WriteLine("PASS failure page, badge, fresh retry, edit, close and removal");
    }

    private static async Task VerifyManagerShutdown(SessionWindow manager, DesktopLibrary library)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var first = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        async Task<System.Net.Sockets.TcpClient> StartLogin(System.Net.Sockets.TcpListener listener)
        {
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var record = library.SaveProfile(null, new SavedComputer(Guid.NewGuid(), "Shutdown fixture",
                new("127.0.0.1", port), null, "viewer", ViewerPreferences.OfficeDefaults, null, false, DateTimeOffset.UtcNow));
            manager.OpenDevice(record);
            var child = manager._sessions[record.Id];
            child._network.SelectedIndex = 1;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            return await listener.AcceptTcpClientAsync(timeout.Token);
        }

        using var a = await StartLogin(first);
        using var b = await StartLogin(second);
        manager.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, Label("Refresh")))
            .RaiseEvent(new(Button.ClickEvent));
        using var probeA = await first.AcceptTcpClientAsync(timeout.Token);
        using var probeB = await second.AcceptTcpClientAsync(timeout.Token);
        var peers = new[] { a, b, probeA, probeB };
        foreach (var peer in peers)
        {
            var header = new byte[5];
            await peer.GetStream().ReadExactlyAsync(header, timeout.Token);
            if (header[0] != 22 || header[1] != 3)
                throw new IOException("Expected pending TLS handshakes for login and presence");
        }
        var children = manager._sessions.Values.ToArray();
        if (children.Length != 2 || children.Any(child => child._lifetime is null))
            throw new IOException("Expected two concurrent login attempts");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drained = false;
        manager.Closed += (_, _) =>
        {
            drained = manager._sessions.Count == 0 && children.All(child => !child.IsVisible &&
                child._current is null && child._lifetime is null && child._video.Surface.Handle == 0);
            closed.TrySetResult();
        };
        manager.Close();
        manager.Close();
        manager.OpenDevice(null);
        await closed.Task.WaitAsync(timeout.Token);
        if (!drained || manager.IsVisible || manager._sessions.Count != 0)
            throw new IOException("Manager closed before pending logins were released");
        foreach (var peer in peers)
        {
            try { await peer.GetStream().CopyToAsync(Stream.Null, timeout.Token); }
            catch (IOException error) when (error.InnerException is System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset }) { }
        }
        Console.WriteLine("PASS repeated manager close drains two pending TLS logins and two presence probes");
    }
}
