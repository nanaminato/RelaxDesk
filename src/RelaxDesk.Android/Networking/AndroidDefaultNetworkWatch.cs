using Android.Content;
using Android.Net;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDefaultNetworkWatch : IDisposable
{
    sealed class Callback(AndroidDefaultNetworkWatch watch) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => watch.OnAvailable(network);
        public override void OnLost(Network network) => watch.OnLost(network);
        public override void OnLinkPropertiesChanged(Network network, LinkProperties properties) =>
            watch.OnLinkPropertiesChanged(network, properties);
    }

    internal static readonly ApprovedDirectPathCache DirectPaths = new();
    readonly ConnectivityManager manager;
    readonly Callback callback;
    readonly DefaultNetworkChange changes;
    readonly long? initialNetworkHandle;
    readonly TaskCompletionSource newDefaultNetwork = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Func<bool> presented;
    readonly Action notify;
    int closed;

    AndroidDefaultNetworkWatch(ConnectivityManager manager, Func<bool> presented, Action notify)
    {
        this.manager = manager;
        this.presented = presented;
        this.notify = notify;
        callback = new(this);
        using var initial = manager.ActiveNetwork;
        initialNetworkHandle = initial?.NetworkHandle;
        changes = new(initialNetworkHandle);
        DirectPaths.ObserveNetwork(initialNetworkHandle);
    }

    public static AndroidDefaultNetworkWatch? Start(Context context, Func<bool> presented, Action notify)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return null;
        var watch = new AndroidDefaultNetworkWatch(manager, presented, notify);
        try
        {
            manager.RegisterDefaultNetworkCallback(watch.callback);
            return watch;
        }
        catch (Exception error) when (error is Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
        {
            watch.Dispose();
            return null;
        }
    }

    void OnAvailable(Network network)
    {
        if (Volatile.Read(ref closed) != 0) return;
        long handle = network.NetworkHandle;
        DirectPaths.ObserveNetwork(handle);
        if (changes.Observe(handle, presented())) notify();
        // RegisterDefaultNetworkCallback also reports the existing network.
        if (handle != initialNetworkHandle) newDefaultNetwork.TrySetResult();
    }

    public async Task<bool> WaitForNewDefaultNetwork(TimeSpan delay, CancellationToken cancellation)
    {
        try
        {
            await newDefaultNetwork.Task.WaitAsync(delay, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    void OnLost(Network network)
    {
        if (Volatile.Read(ref closed) != 0) return;
        DirectPaths.LoseNetwork(network.NetworkHandle);
        if (changes.Lose(network.NetworkHandle, presented())) notify();
    }

    void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
    {
        if (Volatile.Read(ref closed) != 0 || linkProperties.LinkAddresses is not { } addresses) return;
        var snapshot = addresses.Select(address => address.ToString()!)
            .Append($"interface:{linkProperties.InterfaceName}")
            .Concat(linkProperties.Routes
                .Where(route => route.Destination?.PrefixLength == 0)
                .Select(route => $"default:{route.Destination}:{route.Gateway?.HostAddress}"))
            .ToArray();
        DirectPaths.ObserveLink(network.NetworkHandle, snapshot);
        if (changes.ObserveLink(network.NetworkHandle, snapshot, presented())) notify();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            // A callback already queued by Android can still enter after unregistering.
            // Keep its Java peer valid until the runtime collects it.
            try { manager.UnregisterNetworkCallback(callback); }
            catch (Java.Lang.IllegalArgumentException) { }
        }
    }
}
