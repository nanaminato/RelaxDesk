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
        string token = store.Bootstrap(false);
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        async Task Login(string bootstrap, HttpStatusCode expected)
        {
            using var response = await browser.PostAsJsonAsync("/admin/login", new { user = "admin", password, token = bootstrap }, ct);
            Check(response.StatusCode == expected, $"login returned {response.StatusCode}");
        }
        await Login(token, HttpStatusCode.NoContent);
        await Login(token, HttpStatusCode.Unauthorized);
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
