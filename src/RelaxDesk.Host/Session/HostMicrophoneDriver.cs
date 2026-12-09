using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Audio;

namespace RelaxDesk.Host.Session;

internal sealed record HostMicrophoneDriver(string PublicKey, string TlsFingerprint, Func<Task<bool>> IsTrusted)
{
    // Change only after real cross-logon capture isolation has been verified.
    internal static bool ReaderIsolationVerified => BrokerMicrophoneGrant.ReaderIsolationVerified;
    internal static MicrophoneAdmission Admission { get; } = new();
}

internal static partial class HostMicrophoneAttachment
{
    internal static async Task RunToDriver(AttachmentRouter router, MicrophoneAdmission admission, MicrophoneOffer offer,
        Func<MicrophoneScope?> currentTarget, Func<string, CancellationToken, Task> publishTicket,
        HostMicrophoneDriver device, CancellationToken lifetime)
    {
        BrokerMicrophoneConnection? grant = null;
        try
        {
            await Run(router, admission, offer, currentTarget, publishTicket, async (stream, authorized, stop) =>
            {
                var connection = grant ?? throw new UnauthorizedAccessException("Microphone broker grant unavailable");
                if (!authorized()) throw new UnauthorizedAccessException("Microphone driver grant is no longer authorized");
                await MicrophoneReceiveWorker.Run(stream, new VirtualMicrophoneProducer(connection.Handle, connection.Generation),
                    authorized, stop);
            }, lifetime, async (stream, stop) =>
            {
                grant = await BrokerMicrophoneConnection.Open(offer.Epoch, stop, device.PublicKey, device.TlsFingerprint,
                    async (challenge, token) =>
                    {
                        await Wire.Write(stream, challenge, token);
                        return await Wire.Read(stream, token, 2048);
                    });
                if (currentTarget() != offer.Scope || !await device.IsTrusted())
                    throw new UnauthorizedAccessException("Microphone authorization changed before audio started");
            });
        }
        finally { grant?.Dispose(); }
    }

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
