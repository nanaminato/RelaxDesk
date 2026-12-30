using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Connection;

public sealed partial class SessionClient
{
    private sealed record RecoveredVideoPath(IQuicDatagrams Datagrams, IIceVideoPath? Ice, OpusAudioDatagrams? AudioRoot, long Attempt, long Started, RelayUdpProxy? Relay) : IDisposable
    {
        public void Dispose()
        {
            AudioRoot?.Retire();
            try { Datagrams.Dispose(); }
            finally
            {
                Ice?.Dispose();
                if (Relay is not null) _ = Relay.DisposeAsync().AsTask();
            }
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

    private void CloseRecoveredVideo(RecoveredVideoPath? expected = null)
    {
        expected ??= Volatile.Read(ref _recoveredVideoPath);
        if (expected is null || !ReferenceEquals(
            Interlocked.CompareExchange(ref _recoveredVideoPath, null, expected), expected)) return;
        Interlocked.CompareExchange(ref _preparedRecoveryControl, 0, expected.Attempt);
        expected.Dispose();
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
        IPEndPoint? recoveryEndpoint = null, QuicDatagramAttachment.RelayProbe? relayProbe = null)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
        using var pinned = new X509Certificate2((_standbyControl ?? Control).RemoteCertificate!);
        var endpoint = recoveryEndpoint ?? _iceVideo?.LocalProxy ?? new IPEndPoint(_directPeerAddress!, port);
        var candidate = relayProbe is not null ? ConnectRelayQuic!(endpoint.Port, pinned) : ConnectQuic!(endpoint, pinned);
        try
        {
            int budget = await QuicDatagramAttachment.Connect(candidate, ticket, probe.Token, relayProbe);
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
        var session = recoveryLifetime.Token;
        using var network = CancellationTokenSource.CreateLinkedTokenSource(session);
        cancellation = network.Token;
        long started = Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref _lastQuicRecoveryAttempt);
        bool relay = offer.Kind == QuicRecoveryProtocol.RelayOfferKind;
        bool valid = relay ? _supportsRelayRecovery && _mediaGrant is not null && _relayVideoStream && !UsesDirectTcpVideo &&
            QuicRecoveryProtocol.IsRelayOffer(offer, previous) :
            _supportsIceRecovery ? sendDescription is not null && QuicRecoveryProtocol.IsIceOffer(offer, previous) :
            _directPeerAddress is not null && QuicRecoveryProtocol.IsOffer(offer, previous);
        if (!SupportsQuicRecovery || Video.TransportName != "TCP/TLS" || !valid ||
            Interlocked.CompareExchange(ref _lastQuicRecoveryAttempt, offer.Sequence, previous) != previous)
            throw new AuthenticationException("Unexpected QUIC recovery offer");
        RouteStep($"recovery_offer_received path={(relay ? "relay" : _supportsIceRecovery ? "ice" : "direct")} attempt={offer.Sequence}");
        IIceVideoPath? recoveryIce = null;
        RelayUdpProxy? proxy = null;
        var relayProbe = relay ? new QuicDatagramAttachment.RelayProbe(offer.Sequence) : null;
        var diagnostic = _supportsIceRecovery && !relay ? IceRecoveryDiagnostic : null;
        long nominationStarted = 0;
        string stage = "agent";
        bool descriptionSent = false;
        long generation;
        lock (_probeSync)
        {
            generation = _networkGeneration;
            if (_supportsIceRecovery && !relay) _networkProbe = network;
        }
        void Report(string message)
        {
            if (generation == Interlocked.Read(ref _networkGeneration) &&
                offer.Sequence == Interlocked.Read(ref _lastQuicRecoveryAttempt)) ReportIce(message, offer.Sequence);
        }
        void ReportNomination(string result)
        {
            long elapsed = (long)Stopwatch.GetElapsedTime(nominationStarted).TotalMilliseconds;
            nominationStarted = 0;
            Report($"ice_nomination result={result} elapsed_ms={elapsed}");
        }
        try
        {
            if (relay)
            {
                proxy = await _mediaGrant!.Register(offer.Sequence, 0, cancellation, relayProbe!.Enter).ConfigureAwait(false);
                relayProbe.Enter("open");
            }
            else if (_supportsIceRecovery)
            {
                recoveryIce = OpenRecoveryIceVideo is { } openRecovery ? openRecovery(AddressPreference, offer.Sequence - 1) : OpenIceVideo?.Invoke(AddressPreference);
                stage = "gather";
                string? description = recoveryIce is null ? null :
                    await IceVideoProtocol.GatherRecoveryDescription(recoveryIce, cancellation, diagnostic is null ? null : Report);

                stage = "description";
                sendDescription!(QuicRecoveryProtocol.IceDescription(offer.Sequence, description));
                descriptionSent = true;
                using var nomination = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                nomination.CancelAfter(_supportsRelayRecovery ? QuicRecoveryProtocol.RelayIceLimit : QuicRecoveryProtocol.IceNominationLimit);
                if (description is null)
                {
                    Report("ice_fallback reason=no_candidates");
                    return QuicRecoveryProtocol.Result(offer.Sequence, 0);
                }
                stage = "nomination";
                var remote = IceVideoProtocol.ValidateRemote(offer.Text, AddressPreference);
                nominationStarted = Stopwatch.GetTimestamp();
                bool nominated = remote is not null && await recoveryIce!.Nominate(remote, nomination.Token);
                ReportNomination(nominated ? "nominated" : "failed");
                if (nominated) Report("ice_selected " + (recoveryIce!.SelectedRemote?.Diagnostic ?? "remote_family=unknown remote_type=unknown"));
                if (!nominated)
                {
                    Report("ice_fallback reason=nomination_failed");
                    return QuicRecoveryProtocol.Result(offer.Sequence, 0);
                }
            }
            stage = "quic";
            using var binding = proxy?.Route.Lost.Register(static state => ((CancellationTokenSource)state!).Cancel(), network);
            var (candidate, budget) = await ProbeQuicMedia(offer.QuicPort, offer.QuicTicket!, cancellation,
                proxy is not null ? new IPEndPoint(IPAddress.Loopback, proxy.Port) : recoveryIce?.LocalProxy, relayProbe);
            relayProbe?.Enter("media");
            lock (_probeSync)
            {
                if (ReferenceEquals(_networkProbe, network)) _networkProbe = null;
                if (cancellation.IsCancellationRequested)
                {
                    candidate.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
            }
            var audioRoot = !relay && _negotiatedAudioDatagrams && OpusAudioDatagrams.CanCarry(budget, SystemAudioOpusBitrate)
                ? new OpusAudioDatagrams(candidate, budget, offer.QuicTicket!) : null;
            var receiveVideo = audioRoot is not null ? audioRoot.ReceiveVideo :
                (Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>)candidate.ReceiveAsync;
            if (relayProbe is { Retries: > 0 })
                receiveVideo = ct => relayProbe.ReceiveVideo(candidate, budget, ct);
            var channel = new DatagramVideoChannel(budget, candidate.SendAsync, receiveVideo,
                DisplayVersion != 0, VideoVersion != 0, detectSilence: true, missingTailDetected: () => MissingVideoTailDetected?.Invoke(),
                recoveryDiagnostic: diagnostic is null ? VideoReceiveDiagnostic : Report)
            {
                TrackAvcKeyProgress = TrackAvcKeyProgress,
                RelayLoss = relay ? new RelayFrameLoss() : null,
                LargeFrameLost = OnLargeFrameLost, KeyFrameRepair = KeyFrameRepair, ReorderBudget = ReorderBudget,
                AdaptiveReorder = AdaptiveReorder, StripedRepair = StripedRepair,
                PredictionRepair = PredictionRepair, PredictionRepaired = PredictionRepaired
            };
            var recovered = new RecoveredVideoPath(candidate, recoveryIce, audioRoot, offer.Sequence, started, proxy);
            if (Video is not AutoFallbackVideoChannel automatic ||
                Interlocked.CompareExchange(ref _recoveredVideoPath, recovered, null) is not null)
            {
                candidate.Dispose();
                throw new InvalidOperationException("No TCP media channel available for QUIC recovery");
            }
            recoveryIce = null;
            proxy = null;
            _datagramVideo = channel;
            Volatile.Write(ref _hostSend, null);
            if (Volatile.Read(ref _videoClosed) != 0)
            {
                CloseRecoveredVideo(recovered);
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("Video closed during QUIC recovery");
            }
            if (!automatic.StageRecovery(channel, offer.Sequence, recovered.Relay?.Route.Lost ?? default))
            {
                CloseRecoveredVideo(recovered);
                throw new InvalidOperationException("UDP recovery candidate already staged");
            }
            if (relayProbe is not null) VideoReceiveDiagnostic?.Invoke(relayProbe.Report("staged"));

            bool controlReady = false;
            if (!relay && _quicRecoveryControl is { CanStage: true } migration && candidate is IQuicReliableStreams streams)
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
            RouteStep($"recovery_staged control={controlReady} attempt={offer.Sequence}");
            return QuicRecoveryProtocol.Result(offer.Sequence, budget, controlReady);
        }
        catch (OperationCanceledException) when (!session.IsCancellationRequested && network.IsCancellationRequested)
        {
            if (relayProbe is not null) VideoReceiveDiagnostic?.Invoke(relayProbe.Report("route_lost"));
            if (!relay && _supportsIceRecovery && !descriptionSent)
                sendDescription!(QuicRecoveryProtocol.IceDescription(offer.Sequence, null));
            return QuicRecoveryProtocol.Result(offer.Sequence, 0);
        }
        catch (Exception error) when (!session.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
        {
            if (relay)
            {
                bool unavailable = error is AuthenticationException or DllNotFoundException or EntryPointNotFoundException;
                VideoReceiveDiagnostic?.Invoke(relayProbe!.Report(unavailable ? "unavailable" :
                    error is OperationCanceledException ? "timeout" : "failed"));
                if (unavailable) return QuicRecoveryProtocol.RelayUnavailable(offer.Sequence);
            }
            else if (_supportsIceRecovery)
            {
                if (!descriptionSent) sendDescription!(QuicRecoveryProtocol.IceDescription(offer.Sequence, null));
                if (nominationStarted != 0)
                    ReportNomination(error is OperationCanceledException ? "timeout" : "failed");
                Report($"ice_fallback reason={stage}_{(error is OperationCanceledException ? "timeout" : "failed")}");
            }
            return QuicRecoveryProtocol.Result(offer.Sequence, 0);
        }
        finally
        {
            lock (_probeSync)
                if (ReferenceEquals(_networkProbe, network)) _networkProbe = null;
            recoveryIce?.Dispose();
            if (proxy is not null) await proxy.DisposeAsync();
        }
    }
}
