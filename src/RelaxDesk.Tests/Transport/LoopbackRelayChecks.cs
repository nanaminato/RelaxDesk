using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Session;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

static partial class LoopbackRelayChecks
{
    private sealed class RankingClock : TimeProvider
    {
        private Action? _expire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromMilliseconds(40) || period != Timeout.InfiniteTimeSpan)
                throw new IOException("Unexpected ranking timer");
            _expire = () => callback(state);
            return new Alarm();
        }

        internal void Expire() => (_expire ?? throw new IOException("Ranking window never opened"))();
        private sealed class Alarm : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class ReportedPeerTransport(Stream stream, IPAddress? peer) : ISessionTransport
    {
        public ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation) =>
            ValueTask.FromResult(new SessionStream(stream, peer));
    }

    private sealed class UnexpectedTransport : ISessionTransport
    {
        public ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation) =>
            throw new InvalidOperationException("Direct-only called the configured fallback transport");
    }

    public static async Task Run()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            count++;
        }
        await CheckDiscovery(Check);
        using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            bool directCancelled = false;
            using var relayStream = new SslStream(new MemoryStream());
            var relayDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var directWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fallbackTask = ControlPathRace.Open(async token =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return null; }
                catch (OperationCanceledException) { directCancelled = true; throw; }
            }, _ =>
            {
                relayStarted.SetResult();
                return Task.FromResult(relayStream);
            }, budget.Token, (duration, token) => duration.TotalMilliseconds switch
            {
                550 => relayDelay.Task.WaitAsync(token),
                40 => directWindow.Task.WaitAsync(token),
                _ => throw new InvalidOperationException($"Unexpected path timer {duration}")
            });
            Check(!relayStarted.Task.IsCompleted, "Relay started before the direct head start expired");
            relayDelay.SetResult();
            await relayStarted.Task.WaitAsync(budget.Token);
            Check(!fallbackTask.IsCompleted, "Relay was selected before the direct preference window expired");
            directWindow.SetResult();
            var fallback = await fallbackTask.WaitAsync(budget.Token);
            Check(fallback.Relay == relayStream && fallback.Direct is null && directCancelled,
                "Relay waited for the stalled direct candidate or failed to cancel it");

            using var earlyRelay = new SslStream(new MemoryStream());
            var early = await ControlPathRace.Open(_ => Task.FromResult<PinnedControlCandidates.Path?>(null),
                    _ => Task.FromResult(earlyRelay), budget.Token, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token))
                .WaitAsync(budget.Token);
            Check(early.Relay == earlyRelay && early.Direct is null,
                "A direct probe with no reachable candidates delayed Relay");

            using var directStream = new SslStream(new MemoryStream());
            var ready = new TaskCompletionSource<PinnedControlCandidates.Path?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var preferenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var losingRelay = new SslStream(new MemoryStream());
            var path = new PinnedControlCandidates.Path(directStream, IPAddress.Loopback, 48200, new("127.0.0.1", 48200));
            var selection = ControlPathRace.Open(token => ready.Task.WaitAsync(token), _ => Task.FromResult(losingRelay),
                budget.Token, (duration, token) =>
                {
                    if (duration.TotalMilliseconds == 550) return Task.CompletedTask;
                    preferenceStarted.SetResult();
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                });
            await preferenceStarted.Task.WaitAsync(budget.Token);
            ready.SetResult(path);
            var selected = await selection.WaitAsync(budget.Token);
            Check(selected.Direct == path && selected.Relay is null && !losingRelay.CanRead,
                "A near-simultaneous direct winner leaked the provisional Relay stream");

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            using var provisionalRelay = new SslStream(new MemoryStream());
            var cancellationWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledRace = ControlPathRace.Open(async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            }, _ => Task.FromResult(provisionalRelay), cancellation.Token, (duration, token) =>
            {
                if (duration.TotalMilliseconds == 550) return Task.CompletedTask;
                cancellationWindow.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
            await cancellationWindow.Task.WaitAsync(budget.Token);
            await cancellation.CancelAsync();
            bool cancelled = false;
            try { await cancelledRace.WaitAsync(budget.Token); }
            catch (OperationCanceledException) when (!budget.IsCancellationRequested) { cancelled = true; }
            Check(cancelled && !provisionalRelay.CanRead,
                "Cancellation selected or leaked the provisional Relay stream");

            using var cleanupCancellation = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            using var lateDirect = new SslStream(new MemoryStream());
            using var selectedRelay = new SslStream(new MemoryStream());
            var joining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new TaskCompletionSource<PinnedControlCandidates.Path?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupRace = ControlPathRace.Open(async token =>
            {
                using var registration = token.Register(() => joining.TrySetResult());
                return await late.Task;
            }, _ => Task.FromResult(selectedRelay), cleanupCancellation.Token, (_, _) => Task.CompletedTask);
            await joining.Task.WaitAsync(budget.Token);
            await cleanupCancellation.CancelAsync();
            late.SetResult(path with { Stream = lateDirect });
            bool cancelledDuringCleanup = false;
            try { await cleanupRace.WaitAsync(budget.Token); }
            catch (OperationCanceledException) when (!budget.IsCancellationRequested) { cancelledDuringCleanup = true; }
            Check(cancelledDuringCleanup && !lateDirect.CanRead && !selectedRelay.CanRead,
                "Cancellation during loser cleanup returned a selected stream or leaked either stream");

            using var rejectedRelay = new SslStream(new MemoryStream());
            var identityProbe = new TaskCompletionSource<PinnedControlCandidates.Path?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleaningRejectedPath = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rejectedRace = ControlPathRace.Open(async token =>
            {
                using var registration = token.Register(() => cleaningRejectedPath.TrySetResult());
                return await identityProbe.Task;
            }, _ => Task.FromResult(rejectedRelay), budget.Token, (_, _) => Task.CompletedTask);
            await cleaningRejectedPath.Task.WaitAsync(budget.Token);
            identityProbe.SetException(new AuthenticationException("Host certificate mismatch"));
            bool identityRejectedDuringCleanup = false;
            try { await rejectedRace.WaitAsync(budget.Token); }
            catch (AuthenticationException) { identityRejectedDuringCleanup = true; }
            Check(identityRejectedDuringCleanup && !rejectedRelay.CanRead,
                "A late identity rejection returned or leaked the provisional Relay stream");
        }

        // Invalid endpoints never start a listener.
        foreach (var (port, listen) in new[] { (0, 0), (65536, 0), (3389, -1), (3389, 65536) })
        {
            bool rejected = false;
            try { await using var invalid = LoopbackTcpRelay.Start(port, listen); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, $"invalid relay endpoint accepted: {port}/{listen}");
        }
        using (var directOnly = new SessionClient
               {
                   PathPreference = ConnectionPathPreference.DirectOnly,
                   Transport = new UnexpectedTransport()
               })
        using (var relayOnly = new SessionClient { PathPreference = ConnectionPathPreference.RelayOnly })
        {
            foreach (var client in new[] { directOnly, relayOnly })
            {
                bool rejected = false;
                try { await client.ConnectByPinnedApproval("127.0.0.1", 1, new string('A', 64), default); }
                catch (RequiredConnectionPathUnavailableException error)
                {
                    rejected = error.Preference == client.PathPreference && !ConnectionRecovery.IsTransient(error);
                }
                Check(rejected, "The required path was absent but the client did not fail closed");
            }
        }

        using var alternate = new TcpListener(IPAddress.Loopback, 0);
        alternate.Start();
        int alternatePort = ((IPEndPoint)alternate.LocalEndpoint).Port;
        using var requiredDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (string host in new[] { "127.0.0.1", "::ffff:127.0.0.1" })
        {
            using var restricted = new SessionClient
            {
                Transport = DirectTcpSessionTransport.Instance,
                AddressPreference = AddressFamilyPreference.IPv6Only
            };
            bool familyRejected = false;
            try { await restricted.ConnectByPinnedApproval(host, alternatePort, new string('A', 64), requiredDeadline.Token); }
            catch (DirectAddressFamilyUnavailableException error) { familyRejected = !ConnectionRecovery.IsTransient(error); }
            Check(familyRejected && !alternate.Pending(), "Forbidden direct socket opened before literal filtering");
        }

        foreach (var family in new[] { AddressFamilyPreference.IPv4Only, AddressFamilyPreference.IPv6Only })
        {
            string forbiddenHost = family == AddressFamilyPreference.IPv4Only ? "::1" : "::ffff:127.0.0.1";
            using var restricted = new SessionClient
            {
                Transport = new UnexpectedTransport(),
                PathPreference = ConnectionPathPreference.DirectOnly,
                AddressPreference = family,
                AdditionalDirectEndpoints = [new(forbiddenHost, alternatePort)]
            };
            bool familyRejected = false;
            try { await restricted.ConnectByPinnedApproval("device", 1, new string('A', 64), requiredDeadline.Token); }
            catch (DirectAddressFamilyUnavailableException) { familyRejected = true; }
            Check(familyRejected && !alternate.Pending(), "Direct-only did not report the blocked address family");
        }

        foreach (var peer in new IPAddress?[] { null, IPAddress.Loopback.MapToIPv6() })
        {
            using var raw = new MemoryStream();
            using var restricted = new SessionClient
            {
                Transport = new ReportedPeerTransport(raw, peer),
                AddressPreference = AddressFamilyPreference.IPv6Only
            };
            bool familyRejected = false;
            try { await restricted.ConnectByPinnedApproval("::1", 1, new string('A', 64), requiredDeadline.Token); }
            catch (DirectAddressFamilyUnavailableException) { familyRejected = true; }
            Check(familyRejected && !raw.CanRead && raw.ToArray().Length == 0, "Unverified direct peer reached TLS or leaked its stream");
        }

        using var inactive = new TcpListener(IPAddress.Loopback, 0);
        inactive.Start();
        int inactivePort = ((IPEndPoint)inactive.LocalEndpoint).Port;
        inactive.Stop();
        using (var specified = new SessionClient
               {
                   PathPreference = ConnectionPathPreference.SpecifiedDirect,
                   RequiredDirectEndpoint = new("127.0.0.1", inactivePort),
                   AdditionalDirectEndpoints = [new("127.0.0.1", alternatePort)],
                   Transport = new UnexpectedTransport()
               })
        {
            bool rejected = false;
            try { await specified.ConnectByPinnedApproval("127.0.0.1", alternatePort, new string('A', 64), requiredDeadline.Token); }
            catch (RequiredConnectionPathUnavailableException error)
            {
                rejected = error.Preference == ConnectionPathPreference.SpecifiedDirect &&
                           error.InnerException is SocketException;
            }
            Check(rejected && !alternate.Pending(), "A specified but unreachable address fell back to another entrance");
        }

        int alternateDials = 0;
        using var preferredStream = new MemoryStream();
        using (var preferred = await DirectTcpSessionTransport.RaceFamilies([[IPAddress.IPv6Loopback], [IPAddress.Loopback]],
                   (addresses, _) =>
                   {
                       if (addresses[0].Equals(IPAddress.IPv6Loopback)) return Task.FromResult(preferredStream);
                       alternateDials++;
                       return Task.FromResult(new MemoryStream());
                   }, default))
            Check(ReferenceEquals(preferred, preferredStream) && alternateDials == 0,
                "A completed preferred-family probe still dialed the alternate family");

        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start(4);
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        // This listener spans several independent probes; each probe has its own deadline.
        using var echoStop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var echoServer = Echo(echo, echoStop.Token);
        if (Socket.OSSupportsIPv6)
        {
            using var selected = await DirectTcpSessionTransport.RaceFamilies([[IPAddress.IPv6Loopback], [IPAddress.Loopback]],
                echoPort, echoStop.Token);
            Check(((IPEndPoint)selected.Client.RemoteEndPoint!).Address.Equals(IPAddress.Loopback),
                "IPv4 direct candidate was not selected when IPv6 was unavailable");
        }
        var resolved = await DirectTcpSessionTransport.Instance.OpenAsync("localhost", echoPort, SessionStreamKind.Control, echoStop.Token);
        using (resolved.Stream)
            Check(resolved.DirectPeerAddress?.Equals(IPAddress.Loopback) == true, "Direct transport lost the selected peer address");

        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) continue;
            if (!(await Dns.GetHostAddressesAsync("localhost", echoStop.Token)).Contains(address)) continue;
            using var local = new TcpListener(address, 0);
            local.Start();
            int port = ((IPEndPoint)local.LocalEndpoint).Port;
            var policy = address.Equals(IPAddress.Loopback) ? AddressFamilyPreference.IPv4Only : AddressFamilyPreference.IPv6Only;
            var connection = await new DirectTcpSessionTransport(policy).OpenAsync("localhost", port,
                SessionStreamKind.ClipboardRecovery, echoStop.Token);
            using (connection.Stream)
            using (var peer = await local.AcceptTcpClientAsync(echoStop.Token))
                Check(address.Equals(connection.DirectPeerAddress), "Recovery lost strict DNS family");
        }

        using (var correct = new TcpListener(IPAddress.Loopback, 0))
        using (var impostor = new TcpListener(IPAddress.Loopback, 0))
        using (var directDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (var certificate = SessionCertificate.Create())
        using (var wrongCertificate = SessionCertificate.Create())
        {
            correct.Start();
            impostor.Start();
            using var offer = new MemoryStream();
            await DirectTcpCandidates.Send(offer, (IPEndPoint)correct.LocalEndpoint, false, directDeadline.Token);
            offer.Position = 0;
            var configured = await DirectTcpCandidates.Receive(offer, directDeadline.Token);
            Check(configured.SequenceEqual([(IPEndPoint)correct.LocalEndpoint]), "Direct TCP candidate did not round-trip");

            using var mappedOffer = new MemoryStream();
            await DirectTcpCandidates.Send(mappedOffer, (IPEndPoint)correct.LocalEndpoint, false, directDeadline.Token,
                "203.0.113.24:443, [2001:db8::24]:8443, 203.0.113.24:443, 127.0.0.1:1, 224.0.0.1:1, example.test:443",
                [IPEndPoint.Parse("203.0.113.24:443"), IPEndPoint.Parse("203.0.113.25:9443")]);
            mappedOffer.Position = 0;
            var mapped = await DirectTcpCandidates.Receive(mappedOffer, directDeadline.Token);
            Check(mapped.SequenceEqual([IPEndPoint.Parse("[2001:db8::24]:8443"), IPEndPoint.Parse("203.0.113.24:443"),
                    IPEndPoint.Parse("203.0.113.25:9443"), .. configured]),
                "Mapped TCP endpoints lost external ports, duplicated candidates, or displaced the LAN candidate");

            foreach (var policy in new[] { AddressFamilyPreference.IPv4Only, AddressFamilyPreference.IPv6Only })
            {
                using var strictOffer = new MemoryStream();
                var v4 = Enumerable.Range(1, 6).Select(i => $"[::ffff:203.0.113.{i}]:8443");
                var v6 = Enumerable.Range(1, 6).Select(i => $"[2001:db8::{i}]:8443");
                bool onlyV4 = policy == AddressFamilyPreference.IPv4Only;
                var entries = onlyV4 ? v6.Concat(v4) : v4.Concat(v6);
                await DirectTcpCandidates.Send(strictOffer, (IPEndPoint)correct.LocalEndpoint, false, directDeadline.Token,
                    "[::ffff:127.0.0.1]:1234," + string.Join(',', entries), preference: policy);
                strictOffer.Position = 0;
                var actual = await DirectTcpCandidates.Receive(strictOffer, directDeadline.Token);
                var expected = onlyV4 ? Enumerable.Range(1, 4).Select(i => IPEndPoint.Parse($"203.0.113.{i}:8443")).Concat(configured)
                    : v6.Take(4).Select(IPEndPoint.Parse);
                Check(actual.SequenceEqual(expected), "Strict offer must normalize and filter before applying its quota");
            }

            string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            Task wrong = Serve(impostor, wrongCertificate, 17);
            using (var rejected = (await DirectTcpCandidates.Probe([(IPEndPoint)impostor.LocalEndpoint], pin, directDeadline.Token, allowLoopbackForTests: true))?.Stream)
                Check(rejected is null, "Unpinned direct candidate prevented Relay fallback");
            await wrong;

            wrong = Serve(impostor, wrongCertificate, 17);
            Task right = Serve(correct, certificate, 42);
            if (await DirectTcpCandidates.Probe(configured, pin, directDeadline.Token) is not null)
                throw new IOException("An automatic candidate was allowed to dial Viewer loopback");
            var chosen = await DirectTcpCandidates.Probe([(IPEndPoint)impostor.LocalEndpoint, .. configured], pin, directDeadline.Token, allowLoopbackForTests: true);
            using (var pinned = chosen?.Stream)
            {
                byte[] marker = new byte[1];
                if (pinned is not null) await pinned.ReadExactlyAsync(marker, directDeadline.Token);
                Check(marker[0] == 42 && chosen!.TcpConnectDuration > TimeSpan.Zero, "Direct candidate race lost the approved Host certificate or TCP timing");
            }
            await Task.WhenAll(wrong, right);

            var validControl = new ConnectionEndpoint("127.0.0.1", ((IPEndPoint)correct.LocalEndpoint).Port);
            var invalidControl = new ConnectionEndpoint("127.0.0.1", ((IPEndPoint)impostor.LocalEndpoint).Port);
            wrong = Serve(impostor, wrongCertificate, 17);
            bool identityRejected = false;
            try
            {
                using var rejected = (await PinnedControlCandidates.Probe([invalidControl], pin, directDeadline.Token))?.Stream;
            }
            catch (AuthenticationException) { identityRejected = true; }
            await wrong;
            Check(identityRejected, "A wrong certificate was treated as ordinary direct unavailability");

            // The endpoint is eligible when its certificate is rejected, then expires before probe arbitration.
            int rejectedHintChecks = 0;
            wrong = Serve(impostor, wrongCertificate, 17);
            using (var expired = await PinnedControlCandidates.Probe([invalidControl], pin, directDeadline.Token,
                       _ => Interlocked.Increment(ref rejectedHintChecks) <= 2))
                Check(expired is null && rejectedHintChecks == 3, "A stale certificate rejection prevented fallback");
            await wrong;

            right = Serve(correct, certificate, 42);
            var forbidden = Enumerable.Range(1, 16).Select(port => new ConnectionEndpoint("::1", port));
            var controlPath = await PinnedControlCandidates.Probe(forbidden.Append(validControl), pin, directDeadline.Token,
                preference: AddressFamilyPreference.IPv4Only);
            using (var pinned = controlPath?.Stream)
            {
                byte[] marker = new byte[1];
                if (pinned is not null) await pinned.ReadExactlyAsync(marker, directDeadline.Token);
                Check(marker[0] == 42 && controlPath!.Address.Equals(IPAddress.Loopback) &&
                      controlPath.Port == validControl.Port, "Verified direct control did not retain the selected TLS stream");
            }
            await right;

            using var staleListener = new TcpListener(IPAddress.Loopback, 0);
            staleListener.Start();
            var cachedControl = new ConnectionEndpoint("127.0.0.1", ((IPEndPoint)staleListener.LocalEndpoint).Port);
            var staleEvaluated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int staleChecks = 0;
            var stale = Serve(staleListener, certificate, 17);
            var configuredServer = ServeConfigured();
            using (var chosenControl = await PinnedControlCandidates.Probe([cachedControl, validControl], pin, directDeadline.Token, source =>
                   {
                       if (source != cachedControl || Interlocked.Increment(ref staleChecks) == 1) return true;
                       staleEvaluated.TrySetResult();
                       return false;
                   }))
            {
                Check(chosenControl?.Source == validControl && staleChecks == 2,
                    "The stale verified cache hint prevented the configured endpoint from winning");
                byte[] marker = new byte[1];
                await chosenControl!.Stream.ReadExactlyAsync(marker, directDeadline.Token);
                Check(marker[0] == 42, "Configured TLS endpoint did not deliver its marker");
            }
            await Task.WhenAll(stale, configuredServer);

            async Task ServeConfigured()
            {
                await staleEvaluated.Task.WaitAsync(directDeadline.Token);
                await Serve(correct, certificate, 42);
            }

            var localhost = (await Dns.GetHostAddressesAsync("localhost", directDeadline.Token))
                .Where(IPAddress.IsLoopback).DistinctBy(address => address.AddressFamily).ToArray();
            if (localhost.Length == 2)
            {
                using var fastWrongFamily = new TcpListener(localhost[0], 0);
                fastWrongFamily.Start();
                int sharedPort = ((IPEndPoint)fastWrongFamily.LocalEndpoint).Port;
                using var pinnedFamily = new TcpListener(localhost[1], sharedPort);
                pinnedFamily.Start();
                wrong = Serve(fastWrongFamily, wrongCertificate, 17);
                right = Serve(pinnedFamily, certificate, 42);
                using var dualStackPath = await PinnedControlCandidates.Probe([new("localhost", sharedPort)], pin, directDeadline.Token);
                byte[] marker = new byte[1];
                if (dualStackPath is not null) await dualStackPath.Stream.ReadExactlyAsync(marker, directDeadline.Token);
                Check(marker[0] == 42 && dualStackPath!.Address.Equals(localhost[1]),
                    "The first TCP handshake prevented a pinned TLS connection on the other address family");
                await Task.WhenAll(wrong, right);
            }

            async Task Serve(TcpListener listener, System.Security.Cryptography.X509Certificates.X509Certificate2 tlsCertificate, byte marker)
            {
                using var peer = await listener.AcceptTcpClientAsync(directDeadline.Token);
                using var tls = new SslStream(peer.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = tlsCertificate }, directDeadline.Token);
                    await tls.WriteAsync(new byte[] { marker }, directDeadline.Token);
                }
                catch (Exception error) when (marker == 17 && error is IOException or AuthenticationException) { }
            }
        }

        foreach (var preference in Enum.GetValues<AddressFamilyPreference>())
        foreach (int delta in new[] { 1, 10, 11, 70 })
        foreach (bool reverse in new[] { false, true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            bool v6 = preference.PreferredFamily() == AddressFamily.InterNetworkV6;
            var preferred = new DirectTcpCandidates.VerifiedPath(new SslStream(new MemoryStream()),
                TimeSpan.FromMilliseconds(10 + delta), new(v6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 1001));
            var other = new DirectTcpCandidates.VerifiedPath(new SslStream(new MemoryStream()),
                TimeSpan.FromMilliseconds(10), new(v6 ? IPAddress.Loopback : IPAddress.IPv6Loopback, 1002));
            var paths = new[] { preferred, other };
            if (reverse) Array.Reverse(paths);
            var chosen = await DirectTcpCandidates.RankVerified(paths.Select(Task.FromResult<DirectTcpCandidates.VerifiedPath?>).ToList(),
                deadline, default, preference);
            using var retained = chosen?.Stream;
            Check(chosen == (preference.Strict() || delta <= 10 ? preferred : other), "TCP family tolerance");
        }

        using (var window = new CancellationTokenSource())
        using (var late = new MemoryStream())
        {
            var clock = new RankingClock();
            var first = new DirectTcpCandidates.VerifiedPath(new SslStream(new MemoryStream()),
                TimeSpan.FromMilliseconds(10), new(IPAddress.Loopback, 2000));
            var arrival = new TaskCompletionSource<DirectTcpCandidates.VerifiedPath?>();
            var choice = DirectTcpCandidates.RankVerified([Task.FromResult<DirectTcpCandidates.VerifiedPath?>(first),
                arrival.Task], window, default, AddressFamilyPreference.PreferIPv6, clock);
            clock.Expire();
            arrival.SetResult(new(new SslStream(late), TimeSpan.FromMilliseconds(1), new(IPAddress.IPv6Loopback, 2001)));
            using var selected = (await choice)?.Stream;
            Check(ReferenceEquals(selected, first.Stream) && !late.CanRead, "Out-of-window TLS winner or leaked late connection");
        }

        using (var rankDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        using (var slowTransport = new MemoryStream())
        using (var fastTransport = new MemoryStream())
        {
            var slow = new DirectTcpCandidates.VerifiedPath(new SslStream(slowTransport), TimeSpan.FromMilliseconds(40));
            var fast = new DirectTcpCandidates.VerifiedPath(new SslStream(fastTransport), TimeSpan.FromMilliseconds(5));
            var ranked = await DirectTcpCandidates.RankVerified([Task.FromResult<DirectTcpCandidates.VerifiedPath?>(slow),
                Task.FromResult<DirectTcpCandidates.VerifiedPath?>(fast)], rankDeadline, default);
            using var selected = ranked?.Stream;
            Check(ranked == fast && !slowTransport.CanRead && fastTransport.CanRead,
                "TCP ranking kept the first verified connection instead of the candidate with the shorter connect time");
        }

        await using var relay = LoopbackTcpRelay.Start(echoPort);
        Check(relay.IsListening && relay.ListenPort is > 0 and <= 65535, "relay did not bind a loopback port");
        Check(!relay.ListenPort.Equals(echoPort), "relay reused the target port");
        Check(relay.TargetPort == echoPort, "relay target mismatch");

        using (var client = new TcpClient { NoDelay = true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token);
            using var stream = client.GetStream();
            byte[] payload = [1, 2, 3, 4, 5, 0, 255, 128];
            await stream.WriteAsync(payload, deadline.Token);
            byte[] response = new byte[payload.Length];
            int read = 0;
            while (read < response.Length)
            {
                int chunk = await stream.ReadAsync(response.AsMemory(read), deadline.Token);
                if (chunk == 0) break;
                read += chunk;
            }
            Check(read == payload.Length && response.AsSpan().SequenceEqual(payload), "relay did not forward bytes");
            relay.StopAccepting();
            Check(!relay.IsListening, "sealed relay still reports listening");
            using var reconnect = new TcpClient();
            bool reconnectRefused = false;
            try { await reconnect.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token); }
            catch (SocketException) { reconnectRefused = true; }
            Check(reconnectRefused, "sealed relay accepted a reconnect");
            await stream.WriteAsync(new byte[] { 42 }, deadline.Token);
            Check(await stream.ReadAsync(response.AsMemory(0, 1), deadline.Token) == 1 && response[0] == 42,
                "sealing the relay interrupted the existing transfer");
        }

        // The relay reports exactly one accepted connection and can be disposed independently.
        for (int attempt = 0; attempt < 40 && relay.Accepted == 0; attempt++) await Task.Delay(25);
        Check(relay.Accepted == 1, "relay accepted counter mismatch");

        await relay.DisposeAsync();
        Check(!relay.IsListening, "relay still reports listening after dispose");
        bool refused = false;
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException) { refused = true; }
        Check(refused, "relay port still accepts after dispose");

        // The relay remains usable for a second cycle (session reconnect).
        await using (var second = LoopbackTcpRelay.Start(echoPort))
        {
            using var client = new TcpClient { NoDelay = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(IPAddress.Loopback, second.ListenPort, deadline.Token);
            using var stream = client.GetStream();
            await stream.WriteAsync("ping"u8.ToArray(), deadline.Token);
            byte[] response = new byte[4];
            int read = 0;
            while (read < 4)
            {
                int chunk = await stream.ReadAsync(response.AsMemory(read), deadline.Token);
                if (chunk == 0) break;
                read += chunk;
            }
            Check(read == 4 && response.AsSpan().SequenceEqual("ping"u8), "second relay cycle failed");
        }

        await echoStop.CancelAsync();
        try { await echoServer; } catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        echo.Stop();

        // Generated connection files must target only the relay's loopback port.
        string file = RdpConnectionFile.Build(13389, 1920, 1080);
        Check(file.Contains("full address:s:127.0.0.1:13389", StringComparison.Ordinal), "rdp file destination");
        Check(file.Contains("authentication level:i:0", StringComparison.Ordinal), "rdp file disables proxy authentication prompts");
        Check(file.Contains("desktopwidth:i:1920", StringComparison.Ordinal) && file.Contains("desktopheight:i:1080", StringComparison.Ordinal), "rdp file resolution");
        Check(!file.Contains("full address:s:127.0.0.1:3389", StringComparison.Ordinal), "rdp file must not use the blocked loopback port");
        Console.WriteLine($"PASS {count} loopback relay and RDP connection file checks");
    }

    private static async Task Echo(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    using var stream = client.GetStream();
                    byte[] buffer = new byte[4096];
                    try
                    {
                        while (true)
                        {
                            int read = await stream.ReadAsync(buffer, token);
                            if (read == 0) return;
                            await stream.WriteAsync(buffer.AsMemory(0, read), token);
                        }
                    }
                    catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
                }
            }, CancellationToken.None);
        }
    }
}