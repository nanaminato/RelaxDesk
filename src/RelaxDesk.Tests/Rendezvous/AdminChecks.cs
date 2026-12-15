using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class AdminChecks
{
    public static async Task Run(string folder, string certPath, string certPassword,
        Func<SocketsHttpHandler> handler, CancellationToken ct)
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        string origin = $"https://127.0.0.1:{((IPEndPoint)tcp.LocalEndpoint).Port}";
        tcp.Stop();
        await using var server = DirectoryServer.Create(["--urls", origin + ";https://127.0.0.1:0",
            "--Admin:Origin", origin, "--Directory:Database", Path.Combine(folder, "admin.db"),
            "--Kestrel:Certificates:Default:Path", certPath, "--Kestrel:Certificates:Default:Password", certPassword,
            "--Logging:LogLevel:Default", "Warning"]);
        await server.StartAsync(ct);
        var store = server.Services.GetRequiredService<ViewerAccessStore>();
        var directory = server.Services.GetRequiredService<DeviceDirectory>();
        var publicUri = new Uri(server.Urls.Single(url => url != origin));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var viewer = new DeviceDirectoryClient(publicUri, directory.ServerId, handler())
            { OpenViewerKey = () => ECDsa.Create(key.ExportParameters(true)) };
        using var browser = new HttpClient(handler()) { BaseAddress = new Uri(origin) };
        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("Admin check: " + name);
        }
        async Task<JsonElement> Manage(string action, string id = "", string fingerprint = "",
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await browser.PostAsJsonAsync("/admin/manage", new { action, id, fingerprint }, ct);
            Check(response.StatusCode == expected, $"{action} returned {response.StatusCode}");
            return expected == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<JsonElement>(ct) : default;
        }
        var remote = IPAddress.Parse("192.0.2.42");
        Check(!AdminEndpoints.AllowsSource(remote, false, []) &&
              AdminEndpoints.AllowsSource(remote, false, [remote.MapToIPv6()]) &&
              AdminEndpoints.AllowsSource(IPAddress.Loopback, false, []) &&
              AdminEndpoints.AllowsSource(remote, true, []) &&
              AdminEndpoints.AllowsSource(IPAddress.Parse("2001:db8::1"), true, []) &&
              !AdminEndpoints.AllowsSource(null, true, []), "public admin source opt-in");
        Check(ViewerAccess.AdminPage(origin)?.AbsoluteUri == origin + "/admin/" &&
              ViewerAccess.AdminPage(origin, approval: true)?.AbsoluteUri == origin + "/admin/#approve" &&
              ViewerAccess.AdminPage(origin + "/#devices", approval: true) is null,
            "Viewer opens only fixed admin routes");
        using (var blocked = await browser.GetAsync(new Uri(publicUri, "/admin/"), ct))
            Check(blocked.StatusCode == HttpStatusCode.NotFound, "public listener");
        string page = await browser.GetStringAsync("/admin/", ct);
        Check(page.Contains("<relay-admin>") && page.Contains("src=\"/admin/main.js\"") &&
            page.Contains("href=\"/admin/styles.css\"") && !page.Contains("<style") && !page.Contains("<base"),
            "Angular entry point respects the admin content security policy");
        foreach (string file in new[] { "main.js", "styles.css", "icon.svg", "3rdpartylicenses.txt" })
        {
            Check((await browser.GetStringAsync("/admin/" + file, ct)).Length > 100, file);
            using var publicAsset = await browser.GetAsync(new Uri(publicUri, "/admin/" + file), ct);
            Check(publicAsset.StatusCode == HttpStatusCode.NotFound, "restricted Angular asset " + file);
        }
        await Manage("issue", expected: HttpStatusCode.Forbidden);
        browser.DefaultRequestHeaders.Add("Origin", origin);
        browser.DefaultRequestHeaders.Add("X-RelaxDesk-Admin", "1");
        await Manage("issue", expected: HttpStatusCode.Unauthorized);
        async Task ChangePolicy(string name, bool enabled, HttpStatusCode expected = HttpStatusCode.NoContent,
            string? password = null)
        {
            using var result = await browser.PostAsJsonAsync("/admin/policy", new { name, enabled, password }, ct);
            Check(result.StatusCode == expected, $"policy {name} returned {result.StatusCode}");
        }
        await ChangePolicy("AllowGuestP2P", true, HttpStatusCode.Unauthorized);
        string token = store.Bootstrap(false);
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        async Task Login(string bootstrap, HttpStatusCode expected)
        {
            using var response = await browser.PostAsJsonAsync("/admin/login", new { user = "admin", password, token = bootstrap }, ct);
            Check(response.StatusCode == expected, $"login returned {response.StatusCode}");
        }
        await Login(token, HttpStatusCode.NoContent);
        await Login(token, HttpStatusCode.Unauthorized);
        await ChangePolicy("DisableRelaySessions", true, HttpStatusCode.BadRequest);
        await ChangePolicy("RequireViewerInvite", true);
        using var untrusted = new HttpClient(handler()) { BaseAddress = publicUri };
        async Task CheckReservation(HttpStatusCode expected)
        {
            using var result = await untrusted.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                new DeviceRelayRequest(directory.ServerId, "123456789", "unused"), ct);
            Check(result.StatusCode == expected, $"reservation returned {result.StatusCode}");
        }
        await CheckReservation(HttpStatusCode.Unauthorized);
        await ChangePolicy("RequireViewerInvite", false, HttpStatusCode.Forbidden, "invalid password");
        await CheckReservation(HttpStatusCode.Unauthorized);
        await ChangePolicy("RequireViewerInvite", false, password: password);
        await CheckReservation(HttpStatusCode.NotFound);
        await ChangePolicy("RequireViewerInvite", true);
        await ChangePolicy("AllowGuestP2P", true);
        var guest = await untrusted.GetFromJsonAsync<JsonElement>("/v1/guest-p2p", ct);
        Check(guest.GetProperty("enabled").GetBoolean(), "guest capability enabled");
        var before = server.Services.GetRequiredService<AccessPolicies>().GuestLifetime;
        await ChangePolicy("AllowGuestP2P", false);
        guest = await untrusted.GetFromJsonAsync<JsonElement>("/v1/guest-p2p", ct);
        Check(!guest.GetProperty("enabled").GetBoolean() && before.IsCancellationRequested, "guest cancellation");
        var saved = new AccessPolicies(server.Configuration, store);
        Check(saved.Restricted && !saved.Guest, "persisted policy overrides");
        server.Configuration["Access:DisableRelaySessions"] = "true";
        await ChangePolicy("RequireViewerInvite", true, HttpStatusCode.Conflict);
        await CheckReservation(HttpStatusCode.Forbidden);
        server.Configuration["Access:DisableRelaySessions"] = "false";
        var invitation = (await Manage("issue")).GetProperty("code").GetString()!;
        var overview = await Manage("overview");
        Check(overview.GetProperty("invites").GetArrayLength() == 1 && !overview.ToString().Contains(invitation), "invite masking");
        await Manage("withdraw", ViewerAccess.Hash(invitation), expected: HttpStatusCode.NoContent);
        var cancelled = await viewer.Approval("start", "", ct);
        Check((await viewer.Approval("cancel", cancelled.Code, ct)).Status == "cancelled", "cancel");
        await Manage("approve", cancelled.Code, cancelled.Fingerprint, HttpStatusCode.Conflict);
        var denied = await viewer.Approval("start", "", ct);
        await Manage("reject", denied.Code, denied.Fingerprint);
        Check((await viewer.Approval("poll", denied.Code, ct)).Status == "rejected", "denied");
        var start = await viewer.Approval("start", "", ct);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stranger = new DeviceDirectoryClient(publicUri, directory.ServerId, handler())
            { OpenViewerKey = () => ECDsa.Create(otherKey.ExportParameters(true)) };
        Check((await stranger.Approval("cancel", start.Code, ct)).Status == "expired", "isolated owner");
        var fingerprint = (await Manage("inspect", start.Code)).GetProperty("fingerprint").GetString()!;
        Check(start.Status == "pending" && fingerprint == start.Fingerprint, "fingerprint");
        await Manage("approve", start.Code, "incorrect", HttpStatusCode.Conflict);
        await Manage("approve", start.Code, fingerprint);
        await Manage("approve", start.Code, fingerprint, HttpStatusCode.Conflict);
        Check((await viewer.Approval("poll", start.Code, ct)).Status == "approved", "approval");
        Check(await viewer.RequestApproval(_ => throw new InvalidOperationException("Approved Viewer prompted again"), ct),
            "approved Viewer recognized");
        await Manage("revoke", store.Active().Single().Id, expected: HttpStatusCode.NoContent);
        Check(!store.Active().Any(), "revocation");
        await Manage("logout", expected: HttpStatusCode.NoContent);
        await Manage("overview", expected: HttpStatusCode.Unauthorized);
        await Login("", HttpStatusCode.NoContent);
        _ = store.Bootstrap(true);
        await Manage("overview", expected: HttpStatusCode.Unauthorized);
        await server.StopAsync(ct);
        Console.WriteLine("PASS admin HTTPS isolation, bootstrap, cookie, origin, invites, Viewer approval, replay, revoke and reset");
    }
}
