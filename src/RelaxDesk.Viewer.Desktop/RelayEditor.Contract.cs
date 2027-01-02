using RelaxDesk.Core.Connection;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class RelayEditor
{
    // The synthetic directory accepts loopback traffic only. No installed user
    // key or certificate is used, and no invitation is sent outside this process.
    internal static async Task Verify(Window owner, DesktopLibrary library)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var tls = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", tls, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.UserKeySet);
        string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        var id = Guid.NewGuid();
        var origin = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        string invitation = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string device = "123456789";
        var saved = new DeviceDirectorySettings(origin, id, pin) { UseSystemProxy = false };
        var result = new DeviceDirectoryEntry(device, DeviceIdentity.Export(key), new string('D', 64));
        var extra = new DeviceDirectorySettings(new Uri("https://example.invalid"), Guid.NewGuid());
        library.RememberDirectory(extra);
        bool trustCertificate = false, trustServer = false;
        int certificates = 0, identities = 0;
        var manager = new RelayEditor(library, false, null, (title, text, _, _, _) =>
        {
            if (title == D("CertificateTitle") && text.Contains(pin, StringComparison.Ordinal))
            {
                certificates++;
                return Task.FromResult(trustCertificate);
            }
            if (title == D("Title") && text.Contains(origin.AbsoluteUri, StringComparison.Ordinal) &&
                text.Contains(id.ToString("D"), StringComparison.Ordinal))
            {
                identities++;
                return Task.FromResult(trustServer);
            }
            throw new IOException("Confirmation missing the directory identity");
        }) { QueryAccess = (_, _) => Task.FromResult(ViewerAccessState.Active) };
        manager.Manage(null);
        manager.Show(owner);
        var discover = Task.Run(ServeDiscovery, token);
        try
        {
            manager._newProxy.IsChecked = false;
            manager._origin.Text = origin.AbsoluteUri;
            await manager.Discover(token);
            if (certificates != 1 || identities != 0 || library.Directories().Length != 1)
                throw new IOException("Rejected certificate persisted");
            trustCertificate = true;
            await manager.Discover(token);
            if (identities != 1 || library.Directories().Length != 1)
                throw new IOException("Unconfirmed directory persisted");
            trustServer = true;
            await manager.Discover(token);
            await discover;
            if (certificates != 3 || identities != 2 || manager.Selected != saved ||
                library.Directories().First() != saved) throw new IOException("Incorrect directory discovery");
            Console.WriteLine("PASS Relay discovery, certificate and server refusal, explicit trust and proxy choice");
        }
        finally
        {
            manager.Close();
            if (!discover.IsCompleted) timeout.Cancel();
            await discover.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (discover.IsFaulted) Console.Error.WriteLine(discover.Exception);
        }
        var serving = Task.Run(Serve, token);
        var detail = new RelayEditor(library, false, null, (_, _, _, _, _) => Task.FromResult(false))
        {
            OpenKey = _ => ECDsa.Create(key.ExportParameters(true))
        };
        detail.Manage(saved);
        detail.Show(owner);
        try
        {
            while (detail._accessQuery is not null) await Task.Delay(15, token);
            if (!detail._activation.IsVisible || !detail._lastConfirmed.IsVisible || detail._headerPanel.IsVisible ||
                !detail._serverId.IsReadOnly || detail._serverId.Text != id.ToString("D"))
                throw new IOException("Details must show identity and automatically check activation");
            detail._invite.Text = invitation;
            await detail.ActivateViewer(token);
            if (!detail._reactivate.IsVisible || detail._invite.Text != "" || detail._activation.IsVisible)
                throw new IOException("Activation was not confirmed");
            detail.ApplyAccess(ViewerAccessState.Revoked);
            if (detail._reactivate.IsVisible || detail._activation.IsVisible) throw new IOException("Revoked access offered activation");
        }
        finally { detail.Close(); }
        var delayed = new TaskCompletionSource<ViewerAccessState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var picker = new RelayEditor(library, true, new(saved, device, result.HostFingerprint),
            (_, message, _, _, _) => Task.FromResult(message.Contains(result.HostFingerprint, StringComparison.Ordinal)))
        {
            OpenKey = _ => ECDsa.Create(key.ExportParameters(true)),
            QueryAccess = (server, _) => server == extra ? delayed.Task : Task.FromResult(ViewerAccessState.Active)
        };
        var dialog = picker.ShowDialog<DeviceRelayTarget?>(owner);
        try
        {
            picker._invite.Text = invitation;
            picker._servers.SelectedIndex = 1;
            if (picker._invite.Text != "" || picker._device.Text != "" || picker._activation.IsVisible)
                throw new IOException("Previous server state retained");
            picker._servers.SelectedIndex = 0;
            delayed.SetResult(ViewerAccessState.Inactive);
            await Task.Delay(25, token);
            if (picker._access.Text != D("AccessActive") || picker._lastConfirmed.IsVisible)
                throw new IOException("A stale access check replaced the selected server status");
            picker._device.Text = "bad";
            await picker.Lookup(token);
            if (picker._status.Text != D("InvalidId")) throw new IOException("Invalid device ID reached lookup");
            if (picker._settingsCard.IsVisible || picker._adminCard.IsVisible || !picker._manageButton.IsVisible)
                throw new IOException("Device selection exposed server editing controls");
            picker._device.Text = device;
            await picker.Lookup(token);
            picker._device.Text = "";
            if (picker._useDevice.IsEnabled || picker._lookupResult.IsVisible)
                throw new IOException("Edited device ID retained the previous lookup");
            picker._device.Text = device;
            await picker.Lookup(token);
            await serving;
            if (dialog.IsCompleted || !picker._useDevice.IsEnabled ||
                picker._lookupResult.Text?.Contains(result.HostFingerprint, StringComparison.Ordinal) != true)
                throw new IOException("Lookup must show the fingerprint and wait for selection");
            picker._useDevice.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (await dialog.WaitAsync(token) is not { } target || target.Directory != saved ||
                target.DeviceId != device || !target.MatchesFingerprint(result.HostFingerprint))
                throw new IOException("Relay target mismatch");
            Console.WriteLine("PASS Relay selector, invitation isolation, signed activation, pinned TLS and device lookup");
        }
        finally
        {
            if (picker.IsVisible) picker.Close();
            timeout.Cancel();
            await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (serving.IsFaulted) Console.Error.WriteLine(serving.Exception);
            library.ForgetDirectory(saved);
            library.ForgetDirectory(extra);
        }

        async Task ServeDiscovery()
        {
            int requests = 0;
            while (requests < 2)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                await using var stream = new SslStream(socket.GetStream());
                string? requestLine;
                StreamReader reader;
                try
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
                    reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    requestLine = await reader.ReadLineAsync(token);
                }
                catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException)
                {
                    // An untrusted handshake is closed before sending HTTP.
                    continue;
                }
                if (requestLine is null) continue;
                if (!requestLine.StartsWith("GET /v1/directory ", StringComparison.Ordinal))
                    throw new IOException("Unexpected directory discovery path");
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                var json = JsonSerializer.Serialize(new DeviceDirectoryServer(id));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n{json}"), token);
                requests++;
            }
        }

        async Task Serve()
        {
            for (int step = 0; step < 6; step++)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                await using var stream = new SslStream(socket.GetStream());
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string path = (await reader.ReadLineAsync(token))!.Split(' ')[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                {
                    int colon = line.IndexOf(':');
                    headers.Add(line[..colon], line[(colon + 1)..].Trim());
                }
                var body = new StringBuilder();
                if (headers.TryGetValue("Content-Length", out string? length)) await ReadBytes(int.Parse(length));
                else
                {
                    while (int.Parse((await reader.ReadLineAsync(token))!, System.Globalization.NumberStyles.HexNumber) is int n && n > 0)
                    {
                        await ReadBytes(n);
                        await reader.ReadLineAsync(token);
                    }
                    await reader.ReadLineAsync(token);
                }
                string expected = step switch { 1 or 2 => ViewerAccess.RedeemPath, 4 or 5 => ViewerAccess.LookupPath, _ => ViewerAccess.StatusPath };
                if (path != expected) throw new IOException("Unexpected Relay operation");
                string status = "200 OK", challenge = "", json = "";
                if (step == 1)
                {
                    if (body.ToString().Contains(invitation)) throw new IOException("Invitation sent before challenge");
                    status = "401 Unauthorized";
                    challenge = $"{ViewerAccess.ChallengeHeader}: {id:N}.{nonce}\r\n";
                }
                else if (step == 2)
                {
                    string identity = headers[ViewerAccess.IdentityHeader];
                    if (identity != DeviceIdentity.Export(key) || !body.ToString().Contains(invitation) ||
                        !key.VerifyData(ViewerAccess.Transcript(id, nonce, path, ViewerAccess.Hash(invitation), "", identity),
                            Convert.FromBase64String(headers[ViewerAccess.SignatureHeader]), HashAlgorithmName.SHA256,
                            DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                        throw new IOException("Invalid invitation proof");
                    status = "204 No Content";
                }
                else if (step is 4 or 5) json = JsonSerializer.Serialize(new DeviceDirectoryLookupResult(id, result));
                else json = JsonSerializer.Serialize(new ViewerStatusResult(id, step == 0 ? "inactive" : "active"));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{challenge}Connection: close\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n{json}"), token);

                async Task ReadBytes(int count)
                {
                    if (count is < 0 or > 4096 || body.Length + count > 4096) throw new IOException("Invalid fixture request");
                    char[] data = new char[count];
                    if (await reader.ReadBlockAsync(data.AsMemory(), token) != count) throw new EndOfStreamException();
                    body.Append(data);
                }
            }
        }
    }
}
