using Android.Content;
using Android.Net;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDefaultNetworkWatch : ConnectivityManager.NetworkCallback
{
    internal static readonly ApprovedDirectPathCache DirectPaths = new();
    readonly ConnectivityManager manager;
    readonly DefaultNetworkChange changes;
    readonly Func<bool> presented;
    readonly Action notify;
    int closed;

    AndroidDefaultNetworkWatch(ConnectivityManager manager, Func<bool> presented, Action notify)
    {
        this.manager = manager;
        this.presented = presented;
        this.notify = notify;
        using var initial = manager.ActiveNetwork;
        changes = new(initial?.NetworkHandle);
        DirectPaths.ObserveNetwork(initial?.NetworkHandle);
    }

    public static AndroidDefaultNetworkWatch? Start(Context context, Func<bool> presented, Action notify)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return null;
        var watch = new AndroidDefaultNetworkWatch(manager, presented, notify);
        try
        {
            manager.RegisterDefaultNetworkCallback(watch);
            return watch;
        }
        catch (Exception error) when (error is Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
        {
            watch.Dispose();
            return null;
        }
    }

    public override void OnAvailable(Network network)
    {
        if (Volatile.Read(ref closed) != 0) return;
        DirectPaths.ObserveNetwork(network.NetworkHandle);
        if (changes.Observe(network.NetworkHandle, presented())) notify();
    }

    public override void OnLost(Network network)
    {
        if (Volatile.Read(ref closed) != 0) return;
        DirectPaths.LoseNetwork(network.NetworkHandle);
        if (changes.Lose(network.NetworkHandle, presented())) notify();
    }

    public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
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

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref closed, 1) == 0)
        {
            try { manager.UnregisterNetworkCallback(this); }
            catch (Java.Lang.IllegalArgumentException) { }
        }
        base.Dispose(disposing);
    }
}
