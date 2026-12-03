using RelaxDesk.Core;
using RelaxDesk.Session;
using RelaxDesk.Windows;

namespace RelaxDesk.Host;

internal sealed record HostMicrophoneDriver(Func<MicrophoneScope, CancellationToken, ValueTask<bool>> Approve)
{
    // Change only after real cross-logon capture isolation has been verified.
    internal static bool ReaderIsolationVerified => BrokerMicrophoneGrant.ReaderIsolationVerified;
    internal static MicrophoneAdmission Admission { get; } = new();
}

internal static partial class HostMicrophoneAttachment
{
    internal static Task RunToDriver(AttachmentRouter router, MicrophoneAdmission admission, MicrophoneOffer offer,
        Func<MicrophoneScope?> currentTarget, Func<string, CancellationToken, Task> publishTicket,
        CancellationToken lifetime) =>
        Run(router, admission, offer, currentTarget, publishTicket, async (stream, authorized, stop) =>
        {
            using var grant = await BrokerMicrophoneConnection.Open(offer.Epoch, stop);
            stop.ThrowIfCancellationRequested();
            if (!authorized()) throw new UnauthorizedAccessException("Microphone driver grant is no longer authorized");
            await MicrophoneReceiveWorker.Run(stream, new VirtualMicrophoneProducer(grant.Handle, grant.Generation),
                authorized, stop);
        }, lifetime);

    internal static Task RunWithProducer(AttachmentRouter router, MicrophoneAdmission admission, MicrophoneOffer offer,
        Func<MicrophoneScope?> currentTarget, Func<string, CancellationToken, Task> publishTicket,
        Func<MicrophoneOffer, Func<bool>, CancellationToken, ValueTask<VirtualMicrophoneProducer>> createProducer,
        CancellationToken lifetime) =>
        Run(router, admission, offer, currentTarget, publishTicket, async (stream, authorized, stop) =>
        {
            stop.ThrowIfCancellationRequested();
            if (!authorized()) throw new UnauthorizedAccessException("Microphone target changed before driver binding");
            var producer = await createProducer(offer, authorized, stop);
            await MicrophoneReceiveWorker.Run(stream, producer, authorized, stop);
        }, lifetime);
}
