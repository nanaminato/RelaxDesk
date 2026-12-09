using RelaxDesk.Core.Audio;

namespace RelaxDesk.Host.Session;

internal static partial class HostMicrophoneAttachment
{
    // The caller supplies the current logon from the local session broker and
    // the sink from an endpoint that enforces reader isolation.
    public static async Task Run(AttachmentRouter router, MicrophoneAdmission admission, MicrophoneOffer offer,
        Func<MicrophoneScope?> currentTarget, Func<string, CancellationToken, Task> publishTicket,
        Func<Stream, Func<bool>, CancellationToken, Task> receive, CancellationToken lifetime,
        Func<Stream, CancellationToken, Task>? authorize = null)
    {
        AttachmentRouter.Slot? slot = null;
        try
        {
            lifetime.ThrowIfCancellationRequested();
            slot = router.RegisterMicrophone(offer);
            var connection = await Open(slot);
            lifetime.ThrowIfCancellationRequested();
            if (!admission.CanWrite(offer, currentTarget()))
                throw new UnauthorizedAccessException("Microphone target changed during attachment");
            await receive(connection.Stream,
                () => admission.CanWrite(offer, lifetime.IsCancellationRequested ? null : currentTarget()), lifetime);
        }
        finally
        {
            admission.Revoke(offer);
            try { slot?.Dispose(); }
            finally { admission.Release(offer); }
        }

        async Task<IncomingConnection> Open(AttachmentRouter.Slot route)
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            var remaining = offer.Remaining;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Microphone offer expired");
            opening.CancelAfter(remaining);
            try
            {
                lifetime.ThrowIfCancellationRequested();
                if (!admission.CanPublish(offer, currentTarget()))
                    throw new UnauthorizedAccessException("Microphone offer is no longer authorized");
                await publishTicket(offer.Ticket, opening.Token);
                var pending = route.Read(opening.Token);
                while (!pending.IsCompleted)
                {
                    try { await pending.WaitAsync(TimeSpan.FromMilliseconds(100), opening.Token); }
                    catch (TimeoutException)
                    {
                        if (offer.Remaining <= TimeSpan.Zero) throw new TimeoutException("Microphone offer expired");
                        if (!admission.CanPublish(offer, currentTarget()))
                            throw new UnauthorizedAccessException("Microphone authorization ended while awaiting attachment");
                    }
                }
                var connection = await pending;
                var authenticatedScope = currentTarget();
                if (authenticatedScope != offer.Scope) throw new UnauthorizedAccessException("Microphone target changed");
                await MicrophoneAttachment.Confirm(connection.Stream, connection.First, admission, offer,
                    authenticatedScope, opening.Token, authorize is null ? null : ct => authorize(connection.Stream, ct));
                return connection;
            }
            catch (OperationCanceledException error) when (!lifetime.IsCancellationRequested && opening.IsCancellationRequested)
            {
                throw new TimeoutException("The Host did not open the microphone attachment before its deadline", error);
            }
        }
    }
}
