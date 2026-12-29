using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Session;

namespace RelaxDesk.Host.Verification;

internal static class HostStatusFixture
{
    public static async Task CheckCandidateQuery()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var shell = new ShellBridge(stop, readCommands: false);
        using var identity = new HostMediaIdentity(persistent: false);
        using var approved = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unknown = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var folder = Directory.CreateTempSubdirectory("relaxdesk-candidate-query-");
        string trustFile = Path.Combine(folder.FullName, "trust.json");
        var trust = new DeviceTrustStore(trustFile);
        string device = DeviceIdentity.Fingerprint(approved);
        var password = PasswordVerifier.Create("candidate-fixture", Guid.NewGuid().ToString("N"));
        string fingerprint = identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var host = new HostAdmission(identity, shell, password, "test-deflate", null, null, null, stop.Token, trust)
            .Run(IPAddress.Loopback, port, automatic: false, stop);
        try
        {
            if ((await Query(unknown)).Length != 0) throw new IOException("Unknown device obtained candidates");
            await trust.Save(device);
            foreach (var invalid in new string?[] { null, "IPv4Only" })
                await Query(approved, policy: invalid);
            if ((await Query(approved, policy: "ipv6Only")).Any(e => e.AddressFamily != AddressFamily.InterNetworkV6))
                throw new IOException("Host offered IPv4 under ipv6Only");
            if ((await Query(approved, useLoginProof: true)).Length != 0)
                throw new IOException("A desktop login signature authorized candidate discovery");
            if (!(await Query(approved)).Contains(new IPEndPoint(IPAddress.Loopback, port)))
                throw new IOException("Approved device did not obtain the Host candidate");
            await trust.Remove(device);
            if ((await Query(approved)).Length != 0) throw new IOException("Revoked device obtained candidates");
            Console.WriteLine("PASS pinned TLS candidate query allows approved devices and denies unknown or revoked devices");
        }
        finally
        {
            await stop.CancelAsync();
            try { await host; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (File.Exists(trustFile)) File.Delete(trustFile);
            folder.Delete();
        }

        async Task<IPEndPoint[]> Query(ECDsa key, bool useLoginProof = false, string? policy = "ipv4Only")
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port, stop.Token);
            using var tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, stop.Token);
            if (!useLoginProof && policy == "ipv4Only")
            {
                var candidates = await ApprovedCandidateQuery.Exchange(tls, fingerprint, key, AddressFamilyPreference.IPv4Only, stop.Token);
                if (candidates.Length != 0)
                {
                    // Simulate a slow forwarder. Leave the client open to verify
                    // both the reply drain and the bounded release of its ingress slot.
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(2));
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    if (await tls.ReadAsync(new byte[1], limit.Token) != 0 || elapsed.ElapsedMilliseconds < 30)
                        throw new IOException("Candidate response closed prematurely or sent extra data");
                }
                return candidates;
            }
            await Wire.Write(tls, new(ApprovedCandidateQuery.RequestKind, DeviceKey: DeviceIdentity.Export(key), AddressFamilyPreference: policy), stop.Token);
            var challenge = await Wire.Read(tls, stop.Token, 2048);
            if (policy is null or "IPv4Only")
            {
                if (challenge != new Packet(ApprovedCandidateQuery.DeniedKind))
                    throw new IOException("Missing or invalid query preference was accepted");
                return [];
            }
            if (challenge.Kind != ApprovedCandidateQuery.ChallengeKind || challenge.Data is not { Length: 32 } nonce)
                throw new IOException("Expected a candidate-domain challenge");
            var proof = useLoginProof ? DeviceIdentity.Sign(key, nonce, fingerprint)
                : DeviceIdentity.SignCandidateQuery(key, nonce, fingerprint);
            await Wire.Write(tls, new(ApprovedCandidateQuery.ProofKind, Data: proof), stop.Token);
            try { return await DirectTcpCandidates.Receive(tls, stop.Token); }
            catch (EndOfStreamException) { return []; }
        }
    }

    public static async Task Run(string? candidateDevice = null, int port = 0, string backend = "test-deflate")
    {
        // Isolated loopback listener, ephemeral certificate and a per-process password.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(port == 0 ? 30 : 70));
        using var shell = new ShellBridge(stop);
        using var identity = new HostMediaIdentity(persistent: false);
        var password = port == 0 ? PasswordVerifier.Create("status-fixture", Guid.NewGuid().ToString("N")) :
            System.Text.Json.JsonSerializer.Deserialize<PasswordVerifier>(
                Environment.GetEnvironmentVariable("RELAXDESK_TEST_PASSWORD_VERIFIER") ?? "")
                is { IsValid: true } verifier ? verifier : throw new InvalidDataException("Missing test verifier");
        Environment.SetEnvironmentVariable("RELAXDESK_TEST_PASSWORD_VERIFIER", null);
        var files = port == 0 ? null : Directory.CreateTempSubdirectory("relaxdesk-path-files-");
        var folder = candidateDevice is null ? null : Directory.CreateTempSubdirectory("relaxdesk-relay-candidates-");
        string? trustFile = folder is null ? null : Path.Combine(folder.FullName, "trust.json");
        try
        {
            var trust = trustFile is null ? null : new DeviceTrustStore(trustFile);
            if (trust is not null) await trust.Save(candidateDevice!);
            await new HostAdmission(identity, shell, password, backend, files?.FullName, null, null, stop.Token, trust)
                .Run(IPAddress.Loopback, port, automatic: false, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (trustFile is not null) File.Delete(trustFile);
            files?.Delete(recursive: true);
            folder?.Delete();
        }
    }
}
