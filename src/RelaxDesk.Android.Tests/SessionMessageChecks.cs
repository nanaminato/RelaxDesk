using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile;

internal static class SessionMessageChecks
{
    public static async Task Run()
    {
        var ids = new HashSet<string>();
        void Check(Exception error, string? expected = null, bool credentials = false, bool replaced = false)
        {
            var mapped = SessionMessages.Resolve(error);
            if (expected != null && mapped.Id != expected ||
                mapped.CredentialsRejected != credentials || mapped.Replaced != replaced)
                throw new InvalidDataException($"Incorrect message ID or action for {error.GetType().Name}");
            ids.Add(mapped.Id);
            if (mapped.ArgumentId is { } argument) ids.Add(argument);
        }

        Check(new PasswordLoginRejectedException(), "err_invalid_credentials", credentials: true);
        Check(new HostAdmissionException(FullControlProtocol.InvalidAddressPolicy), "Devices.FamilyInvalid");
        Check(new DirectAddressFamilyUnavailableException(), "Devices.FamilyUnavailable");
        Check(new HostConsentRejectedException(), "err_host_rejected");
        Check(new AggregateException(new HostAdmissionException(AdmissionFeedback.Locked)), "err_windows_locked");
        Check(new HostAdmissionException(AdmissionFeedback.SignInDenied), "err_signin_denied");
        Check(new HostAdmissionException("sensitive-untrusted-value"), "err_session_state_changed");
        Check(new InvalidOperationException("sensitive-untrusted-value"), "err_unexpected");
        Check(new IOException("sensitive-untrusted-value"), "err_network");
        Check(new IOException("outer", new RelayTransportException(RelayFailure.Closed)), "err_relay_closed");
        Check(new SocketException((int)SocketError.ConnectionRefused), "err_connection_refused");
        Check(new FullControlInputUnavailableException(), "err_input_unavailable");
        Check(new ReconnectExhaustedException(), "err_reconnect_exhausted");
        Check(new VideoCodecUnavailableException(), "video_codec_unavailable");
        Check(new ConnectStepTimeoutException("host-approval"), "err_timeout_approval");
        Check(new ConnectStepTimeoutException("unexpected-internal-step"), "err_timeout_step");
        foreach (var reason in Enum.GetValues<SessionEndReason>())
            Check(new RemoteSessionEndedException(reason), replaced: reason == SessionEndReason.ReplacedByViewer);
        foreach (var failure in Enum.GetValues<RelayFailure>()) Check(new RelayTransportException(failure));
        foreach (string reason in new[] { AdmissionFeedback.DisplayUnavailable, AdmissionFeedback.SessionInactive,
            AdmissionFeedback.DesktopUnavailable, FullControlProtocol.UpdateRequired, FullControlProtocol.LockedConsoleOccupied,
            FullControlProtocol.LockedConsoleUnsupported, VideoSettingsProtocol.PolicyUnavailableKind, TotpExchange.Rejected,
            TotpExchange.Cancelled, "admission-pending-v5", "admission-busy-v5", "admission-rate-limited-v5",
            "admission-rdp-takeover-failed-v1", "takeover-cancel-v5" })
            Check(new HostAdmissionException(reason));

        var folder = Path.Combine(AppContext.BaseDirectory, "Locales");
        var files = Directory.GetFiles(folder, "*.json").Select(path => Path.GetFileName(path)).ToArray();
        HashSet<string>? expectedKeys = null;
        foreach (string language in new[] { "zh-CN", "en", "es", "fr", "ja" })
        {
            var entries = AndroidLocale.Load(language, files, name => File.OpenRead(Path.Combine(folder, name)));
            expectedKeys ??= new(entries.Keys);
            if (!expectedKeys.SetEquals(entries.Keys) || !entries.ContainsKey("Network.PacketLoss") || !entries.ContainsKey("ok"))
                throw new InvalidDataException($"Incomplete Android locale: {language}");
            foreach (string key in ids)
                if (!entries.TryGetValue(key, out var text) || text == key || key == "err_timeout_step" && !text.Contains("{0}"))
                    throw new InvalidDataException($"Missing Android translation {language}/{key}");
        }

        try
        {
            AndroidLocale.Load("en", ["en.common.json", "en.session.json"],
                _ => new MemoryStream("""{"key":"duplicate"}"""u8.ToArray()));
            throw new Exception("Duplicate Android translation key accepted");
        }
        catch (InvalidDataException) { }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var host = await listener.AcceptTcpClientAsync(ct);
        var legacy = AdmissionFeedback.FromRequest(host.GetStream(), new(FullControlProtocol.PasswordRequest));
        var updated = AdmissionFeedback.FromRequest(host.GetStream(),
            new(FullControlProtocol.PasswordRequest, Capabilities: [AdmissionFeedback.Capability]));
        var incoming = new AdmissionFeedback(viewer.GetStream(), true);
        await legacy.Reject(AdmissionFeedback.Locked, ct);
        if (await incoming.Read(ct) != new Packet(AdmissionFeedback.DesktopUnavailable))
            throw new InvalidDataException("Legacy desktop rejection changed");
        await legacy.Reject(AdmissionFeedback.SignInDenied, ct);
        if (await incoming.Read(ct) != new Packet("denied-v2"))
            throw new InvalidDataException("Legacy sign-in rejection changed");
        foreach (var code in new[] { AdmissionFeedback.Locked, AdmissionFeedback.SignInDenied, AdmissionFeedback.DisplayUnavailable,
            AdmissionFeedback.ApprovalTimeout, "denied-v2", FullControlProtocol.PasswordRejected })
        {
            var sent = updated.Reject(code, ct);
            if (sent.IsCompleted) throw new InvalidDataException("Host did not wait for receipt");
            try
            {
                if (await incoming.Read(ct) != new Packet(code) || code is not ("denied-v2" or FullControlProtocol.PasswordRejected))
                    throw new InvalidDataException("Unexpected rejection packet");
            }
            catch (HostAdmissionException e) when (e.Reason == code) { }
            await sent;
        }
        foreach (var malformed in new[] { new Packet(AdmissionFeedback.Capability, Text: FullControlProtocol.Approved),
            new Packet(AdmissionFeedback.Capability, Text: AdmissionFeedback.Locked, Data: [1]) })
        {
            await Wire.Write(host.GetStream(), malformed, ct);
            try { await incoming.Read(ct); throw new InvalidOperationException("Invalid error packet accepted"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine($"PASS {ids.Count} Android message IDs in five languages, legacy rejection, receipts and malformed errors");
    }
}
