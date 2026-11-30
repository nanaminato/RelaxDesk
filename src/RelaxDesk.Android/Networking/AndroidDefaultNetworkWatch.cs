using Android.Content;
using Android.Net;
using RelaxDesk.Core;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDefaultNetworkWatch : ConnectivityManager.NetworkCallback
{
    readonly ConnectivityManager manager;
    readonly DefaultNetworkChange changes;
    readonly Func<bool> presented;
    readonly CancellationTokenSource attempt;
    int changed, closed;

    AndroidDefaultNetworkWatch(ConnectivityManager manager, Func<bool> presented, CancellationTokenSource attempt)
    {
        this.manager = manager;
        this.presented = presented;
        this.attempt = attempt;
        using var initial = manager.ActiveNetwork;
        changes = new(initial?.NetworkHandle);
    }

    public static AndroidDefaultNetworkWatch? Start(Context context, Func<bool> presented, CancellationTokenSource attempt)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return null;
        var watch = new AndroidDefaultNetworkWatch(manager, presented, attempt);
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

    public bool Changed => Volatile.Read(ref changed) != 0;

    public override void OnAvailable(Network network)
    {
        if (Volatile.Read(ref closed) == 0 && changes.Observe(network.NetworkHandle, presented())) RequestRecovery();
    }

    public override void OnLost(Network network)
    {
        if (Volatile.Read(ref closed) == 0 && changes.Lose(network.NetworkHandle, presented())) RequestRecovery();
    }

    void RequestRecovery()
    {
        if (Volatile.Read(ref closed) != 0 || Interlocked.Exchange(ref changed, 1) != 0) return;
        try { attempt.Cancel(); }
        catch (ObjectDisposedException) { }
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
