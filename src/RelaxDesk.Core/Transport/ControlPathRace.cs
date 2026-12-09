using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace RelaxDesk.Core.Transport;

internal static class ControlPathRace
{
    internal sealed record Selection(PinnedControlCandidates.Path? Direct, SslStream? Relay);

    private static readonly TimeSpan RelayDelay = TimeSpan.FromMilliseconds(550);
    private static readonly TimeSpan DirectPreference = TimeSpan.FromMilliseconds(40);

    internal static async Task<Selection> Open(
        Func<CancellationToken, Task<PinnedControlCandidates.Path?>> openDirect,
        Func<CancellationToken, Task<SslStream>> openRelay,
        CancellationToken cancellation,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var direct = openDirect(stop.Token);
        Task<SslStream>? relay = null;
        Selection? selected = null;
        try
        {
            if (await Task.WhenAny(direct, delay(RelayDelay, stop.Token)) == direct &&
                await direct is { } immediate)
                return Select(immediate, null);
            cancellation.ThrowIfCancellationRequested();
            relay = openRelay(stop.Token);
            if (await Task.WhenAny(direct, relay) == direct && await direct is { } first)
                return Select(first, null);

            SslStream relayed;
            try { relayed = await relay; }
            catch (Exception error) when (error is IOException or SocketException)
            {
                if (await direct is { } reachable) return Select(reachable, null);
                throw;
            }
            if (await Task.WhenAny(direct, delay(DirectPreference, stop.Token)) == direct &&
                await direct is { } nearby)
                return Select(nearby, null);
            return Select(null, relayed);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                if (await direct is { } path && path != selected?.Direct) path.Stream.Dispose();
            }
            catch (AuthenticationException) when (selected?.Relay is not null)
            {
                selected.Relay.Dispose();
                cancellation.ThrowIfCancellationRequested();
                throw;
            }
            catch when (direct.IsFaulted || direct.IsCanceled) { }
            if (relay is not null)
            {
                try
                {
                    var stream = await relay;
                    if (stream != selected?.Relay) stream.Dispose();
                }
                catch when (relay.IsFaulted || relay.IsCanceled) { }
            }
            if (selected is not null && cancellation.IsCancellationRequested)
            {
                selected.Direct?.Dispose();
                selected.Relay?.Dispose();
                cancellation.ThrowIfCancellationRequested();
            }
        }

        Selection Select(PinnedControlCandidates.Path? pinned, SslStream? relayed)
        {
            cancellation.ThrowIfCancellationRequested();
            return selected = new(pinned, relayed);
        }
    }
}
