using System.Net;
using System.Security.Cryptography;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed class AdminEndpoints
{
    private const string Cookie = "__Host-RelaxDeskAdmin";
    private sealed record Credentials(string User, string Password, string? Token);
    private sealed record Operation(string Action, string Id, string? Fingerprint);
    private sealed record PolicyChange(string Name, bool? Enabled, string? Password);
    private sealed record Session(string Generation, DateTimeOffset Started, DateTimeOffset Last);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Session> _sessions = [];
    private readonly Queue<DateTimeOffset> _attempts = new();

    internal static bool AllowsSource(IPAddress? address, bool allowPublic, HashSet<IPAddress> allowed)
    {
        if (address is null) return false;
        var ip = address.MapToIPv6();
        return allowPublic || IPAddress.IsLoopback(ip) || allowed.Contains(ip);
    }

    public static void Map(WebApplication app)
    {
        var origin = app.Configuration["Admin:Origin"];
        if (string.IsNullOrWhiteSpace(origin)) return;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("Admin:Origin must be a canonical HTTPS origin without a trailing slash");
        var allowed = app.Configuration.GetSection("Admin:AllowedAddresses").Get<string[]>() ?? [];
        var addresses = allowed.Select(ip => IPAddress.Parse(ip).MapToIPv6()).ToHashSet();
        bool allowPublic = app.Configuration.GetValue<bool>("Admin:AllowPublic");
        if (allowPublic && addresses.Count != 0)
            throw new InvalidOperationException("Choose either Admin:AllowPublic or Admin:AllowedAddresses");
        if (allowPublic) app.Logger.LogWarning("Public HTTPS administration enabled at {Origin}/admin/", origin);
        var admin = new AdminEndpoints();
        var store = app.Services.GetRequiredService<ViewerAccessStore>();
        var policies = app.Services.GetRequiredService<AccessPolicies>();
        var server = app.Services.GetRequiredService<DeviceDirectory>().ServerId;

        app.MapPost(ViewerAccess.ApprovalPath, (HttpContext context, ViewerApproval input) =>
        {
            if (input.Action is not ("start" or "poll" or "cancel") || input.Code is not { Length: <= 8 })
                return Results.BadRequest();
            if (!store.Authorize(context, server, ViewerAccess.ApprovalPath, input.Action, input.Code))
                return Results.Unauthorized();
            var identity = (string)context.Items[typeof(ViewerApproval)]!;
            return store.Request(identity, input) is { } response ? Results.Ok(response) : Results.Conflict();
        });

        var group = app.MapGroup("/admin");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var request = context.Request;
            if (context.Connection.LocalPort != uri.Port ||
                !AllowsSource(context.Connection.RemoteIpAddress, allowPublic, addresses) ||
                !string.Equals(request.Host.Value, uri.Authority, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (HttpMethods.IsPost(request.Method) && (request.Headers.Origin != origin ||
                request.Headers["X-RelaxDesk-Admin"] != "1" || !request.HasJsonContentType()))
                return Results.StatusCode(403);
            return await next(invocation);
        });
        group.MapGet("/", () => Resource("index.html", "text/html; charset=utf-8"));
        group.MapGet("/styles.css", () => Resource("styles.css", "text/css; charset=utf-8"));
        group.MapGet("/icon.svg", () => Resource("icon.svg", "image/svg+xml"));
        group.MapGet("/main.js", () => Resource("main.js", "text/javascript; charset=utf-8"));
        group.MapGet("/3rdpartylicenses.txt", () => Resource("3rdpartylicenses.txt", "text/plain; charset=utf-8"));
        group.MapPost("/login", (HttpContext ctx, Credentials input) => admin.Login(ctx, input, store));
        group.MapPost("/policy", (HttpContext ctx, PolicyChange input) =>
        {
            if (!admin.Authenticated(ctx, store)) return Results.Unauthorized();
            if (input.Enabled is not bool enabled || input.Name is not ("RequireViewerInvite" or "AllowGuestP2P"))
                return Results.BadRequest();
            if (input.Name == "RequireViewerInvite" && !enabled)
            {
                if (!admin.TryPasswordAttempt()) return Results.StatusCode(429);
                if (store.Login("admin", input.Password ?? "", null) is null) return Results.StatusCode(403);
            }
            if (!policies.Set(input.Name, enabled)) return Results.Conflict();
            app.Logger.LogInformation("Administrator updated {Policy} to {Enabled}", input.Name, enabled);
            return Results.NoContent();
        });
        group.MapPost("/manage", (HttpContext ctx, Operation input) =>
        {
            if (!admin.Authenticated(ctx, store)) return Results.Unauthorized();
            if (input.Id is null) return Results.BadRequest();
            switch (input.Action)
            {
                case "logout":
                    lock (admin._gate) admin._sessions.Remove(ctx.Request.Cookies[Cookie]!);
                    ctx.Response.Cookies.Delete(Cookie, CookieSettings());
                    return Results.NoContent();
                case "overview":
                    return Results.Ok(new
                    {
                        server, invites = store.Invitations(),
                        viewers = store.Active().Select(v => new { v.Id, v.Fingerprint, v.Issued }).ToArray(),
                        restricted = policies.Restricted, guest = policies.Guest, disabled = policies.Disabled
                    });
                case "issue": return Results.Ok(new { code = store.Issue() });
                case "withdraw": return store.Withdraw(input.Id) ? Results.NoContent() : Results.Conflict();
                case "revoke":
                    if (!store.Revoke(input.Id)) return Results.Conflict();
                    app.Services.GetRequiredService<RelayBroker>().RevokeViewer(input.Id);
                    return Results.NoContent();
                case "inspect" or "approve" or "reject":
                    var fingerprint = store.Decide(input.Action, input.Id, input.Fingerprint ?? "");
                    return fingerprint is null ? Results.Conflict() : Results.Ok(new { fingerprint });
                default: return Results.BadRequest();
            }
        });
    }

    private static IResult Resource(string name, string type) =>
        Results.Stream(typeof(AdminEndpoints).Assembly.GetManifestResourceStream("Admin." + name)!, type);

    private static CookieOptions CookieSettings() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/"
    };

    private bool TryPasswordAttempt()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            while (_attempts.TryPeek(out var stamp) && now - stamp >= TimeSpan.FromMinutes(1)) _attempts.Dequeue();
            if (_attempts.Count >= 6) return false;
            _attempts.Enqueue(now);
            return true;
        }
    }

    private IResult Login(HttpContext ctx, Credentials input, ViewerAccessStore store)
    {
        if (!TryPasswordAttempt()) return Results.StatusCode(429);
        var now = DateTimeOffset.UtcNow;
        if (store.Login(input.User, input.Password, input.Token) is not { } generation) return Results.Unauthorized();
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            if (_sessions.Count >= 16) _sessions.Remove(_sessions.MinBy(pair => pair.Value.Last).Key);
            _sessions[token] = new(generation, now, now);
        }
        ctx.Response.Cookies.Append(Cookie, token, CookieSettings());
        return Results.NoContent();
    }

    private bool Authenticated(HttpContext ctx, ViewerAccessStore store)
    {
        if (ctx.Request.Cookies[Cookie] is not { Length: 64 } cookie) return false;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(cookie, out var session)) return false;
            var now = DateTimeOffset.UtcNow;
            if (now - session.Last >= TimeSpan.FromMinutes(15) || now - session.Started >= TimeSpan.FromHours(8) ||
                session.Generation != store.Generation())
            {
                _sessions.Remove(cookie);
                return false;
            }
            _sessions[cookie] = session with { Last = now };
            return true;
        }
    }
}
