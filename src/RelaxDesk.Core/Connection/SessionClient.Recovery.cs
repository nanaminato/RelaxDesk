using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Connection;

public sealed partial class SessionClient
{
    private sealed record RecoveredVideoPath(IQuicDatagrams Datagrams, IIceVideoPath? Ice, OpusAudioDatagrams? AudioRoot, long Attempt, long Started) : IDisposable
    {
        public void Dispose()
        {
            AudioRoot?.Retire();
            try { Datagrams.Dispose(); }
            finally { Ice?.Dispose(); }
        }
    }

    internal bool CanRebindVideo => Video is ReplaceableTcpVideo { Revision: 0 };
    internal bool BeginVideoRebind(long sequence) => Video is ReplaceableTcpVideo tcp && tcp.Request(sequence);

    internal async Task RebindVideo(Packet packet, CancellationToken cancellation)
    {
        if (Video is not ReplaceableTcpVideo tcp || _openReplacement is null || !tcp.Accept(packet))
            throw new InvalidDataException("Unsolicited video replacement");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var stream = await _openReplacement(timeout.Token);
            try
            {
                await Wire.Write(stream, new Packet("media-v2", Text: packet.Text), timeout.Token);
                if (await Wire.Read(stream, timeout.Token) != new Packet("media-approved-v2"))
                    throw new AuthenticationException("Video replacement rejected");
                Media = stream;
                tcp.Publish(new TcpTlsVideoChannel(stream, DisplayVersion != 0, VideoVersion != 0));
            }
            catch { stream.Dispose(); throw; }
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Video replacement attachment timed out", error);
        }
    }

    private void CloseQuic()
    {
        Interlocked.Exchange(ref _quic, null)?.Dispose();
        Interlocked.Exchange(ref _iceVideo, null)?.Dispose();
    }

    private void CloseRecoveredVideo()
    {
        Interlocked.Exchange(ref _preparedRecoveryControl, 0);
        Interlocked.Exchange(ref _recoveredVideoPath, null)?.Dispose();
    }

    private void StartStandbyKeepAlive(TcpVideoStandbyWriter writer)
    {
        CancellationToken token;
        lock (_ownedStreams)
        {
            if (_disposed || Volatile.Read(ref _videoClosed) != 0) return;
            _standbyLifetime = new();
            token = _standbyLifetime.Token;
        }
        _ = writer.KeepAlive(token);
    }

    private async Task<(IQuicDatagrams Channel, int Budget)> ProbeQuicMedia(int port, string ticket, CancellationToken cancellation,
        IPEndPoint? recoveryEndpoint = null)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
        using var pinned = new X509Certificate2((_standbyControl ?? Control).RemoteCertificate!);
        var endpoint = recoveryEndpoint ?? _iceVideo?.LocalProxy ?? new IPEndPoint(_directPeerAddress!, port);
        var candidate = ConnectQuic!(endpoint, pinned);
        try
        {
            int budget = await QuicDatagramAttachment.Connect(candidate, ticket, probe.Token);
            return (candidate, budget);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    public Packet? TakeRecoveredControlReady()
    {
        long attempt = Volatile.Read(ref _preparedRecoveryControl);
        return attempt > 0 && Video.TransportName == "UDP" &&
            Interlocked.CompareExchange(ref _preparedRecoveryControl, 0, attempt) == attempt
            ? QuicRecoveryProtocol.ControlReady(attempt) : null;
    }

    public async Task<Packet> ProbeQuicRecovery(Packet offer, CancellationToken cancellation, Action<Packet>? sendDescription = null)
    {
        using var recoveryLifetime = LinkLifetime(cancellation);
        cancellation = recoveryLifetime.Token;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref _lastQuicRecoveryAttempt);
        bool valid = _supportsIceRecovery ? sendDescription is not null && QuicRecoveryProtocol.IsIceOffer(offer, previous) :
            QuicRecoveryProtocol.IsOffer(offer, previous);
        if (!SupportsQuicRecovery || Video.TransportName != "TCP/TLS" || !valid ||
            Interlocked.CompareExchange(ref _lastQuicRecoveryAttempt, offer.Sequence, previous) != previous)
            throw new AuthenticationException("Unexpected QUIC recovery offer");
        IIceVideoPath? recoveryIce = null;
        var diagnostic = _supportsIceRecovery ? IceRecoveryDiagnostic : null;
        string stage = "agent";
        void Report(string message) => ReportIce(message, offer.Sequence);
        try
        {
            if (_supportsIceRecovery)
            {
                recoveryIce = OpenRecoveryIceVideo is { } openRecovery ? openRecovery(AddressPreference, offer.Sequence - 1) : OpenIceVideo?.Invoke(AddressPreference);
                stage = "gather";
                string? description = recoveryIce is null ? null :
                    await IceVideoProtocol.GatherRecoveryDescription(recoveryIce, cancellation, diagnostic is null ? null : Report);
                if (recoveryIce is null) Report("ice_recovery_agent result=unavailable");
                stage = "description";
                sendDescription!(QuicRecoveryProtocol.IceDescription(offer.Sequence, description));
                using var nomination = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                nomination.CancelAfter(QuicRecoveryProtocol.IceNominationLimit);
                if (description is null)
                    return QuicRecoveryProtocol.Result(offer.Sequence, 0);
                stage = "nomination";
                var remote = IceVideoProtocol.ValidateRemote(offer.Text, AddressPreference);
                bool nominated = remote is not null && await recoveryIce!.Nominate(remote, nomination.Token);
                if (nominated) Report("ice_selected " + (recoveryIce!.SelectedRemote?.Diagnostic ?? "remote_family=unknown remote_type=unknown"));
                Report(nominated ? "ice_nomination result=nominated" : "ice_nomination result=failed");
                if (!nominated) return QuicRecoveryProtocol.Result(offer.Sequence, 0);
            }
            stage = "quic";
            var (candidate, budget) = await ProbeQuicMedia(offer.QuicPort, offer.QuicTicket!, cancellation, recoveryIce?.LocalProxy);
            var audioRoot = _negotiatedAudioDatagrams && OpusAudioDatagrams.CanCarry(budget, SystemAudioOpusBitrate)
                ? new OpusAudioDatagrams(candidate, budget, offer.QuicTicket!) : null;
            var receiveVideo = audioRoot is not null ? audioRoot.ReceiveVideo :
                (Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>)candidate.ReceiveAsync;
            var channel = new DatagramVideoChannel(budget, candidate.SendAsync, receiveVideo,
                DisplayVersion != 0, VideoVersion != 0, detectSilence: true, missingTailDetected: () => MissingVideoTailDetected?.Invoke(),
                recoveryDiagnostic: diagnostic is null ? VideoReceiveDiagnostic : Report)
            {
                LargeFrameLost = OnLargeFrameLost, KeyFrameRepair = KeyFrameRepair, ReorderBudget = ReorderBudget,
                AdaptiveReorder = AdaptiveReorder, StripedRepair = StripedRepair,
                PredictionRepair = PredictionRepair, PredictionRepaired = PredictionRepaired
            };
            var recovered = new RecoveredVideoPath(candidate, recoveryIce, audioRoot, offer.Sequence, started);
            if (Video is not AutoFallbackVideoChannel automatic ||
                Interlocked.CompareExchange(ref _recoveredVideoPath, recovered, null) is not null)
            {
                candidate.Dispose();
                throw new InvalidOperationException("No TCP media channel available for QUIC recovery");
            }
            recoveryIce = null;
            _datagramVideo = channel;
            Volatile.Write(ref _hostSend, null);
            if (Volatile.Read(ref _videoClosed) != 0)
            {
                CloseRecoveredVideo();
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("Video closed during QUIC recovery");
            }
            if (!automatic.StageRecovery(channel))
            {
                CloseRecoveredVideo();
                throw new InvalidOperationException("UDP recovery candidate already staged");
            }
            Report("ice_recovery_quic result=staged");
            bool controlReady = false;
            if (_quicRecoveryControl is { CanStage: true } migration && candidate is IQuicReliableStreams streams)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                SslStream? control = null;
                try
                {
                    control = await _openRecoveryControl!(streams, deadline.Token).ConfigureAwait(false);
                    await Wire.Write(control, QuicRecoveryProtocol.ControlBind(offer), deadline.Token).ConfigureAwait(false);
                    if (await Wire.Read(control, deadline.Token, 2048).ConfigureAwait(false) != QuicRecoveryProtocol.ControlBound(offer.Sequence))
                        throw new AuthenticationException("Recovered QUIC control binding rejected");
                    migration.Stage(new TrafficAccountingStream(control, sharedCounters: ControlTrafficCounters));
                    Volatile.Write(ref _preparedRecoveryControl, offer.Sequence);
                    controlReady = true;
                    control = null;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
                {
                    Report($"quic_control_recovery result=unavailable type={error.GetType().Name}");
                }
                finally { control?.Dispose(); }
            }
            return QuicRecoveryProtocol.Result(offer.Sequence, budget, controlReady);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
        {
            Report($"ice_recovery_{stage} result={(error is OperationCanceledException ? "timeout" : "failed")}");
            return QuicRecoveryProtocol.Result(offer.Sequence, 0);
        }
        finally { recoveryIce?.Dispose(); }
    }
}
