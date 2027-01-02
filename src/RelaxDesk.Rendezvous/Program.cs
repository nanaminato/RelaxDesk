using System.Threading.RateLimiting;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Rendezvous;

if (args is ["--init-admin" or "--reset-admin" or "--issue-viewer-invite" or "--list-viewers" or "--revoke-viewer", .. var options])
{
    bool revoke = args[0] == "--revoke-viewer";
    if (revoke && (options.Length == 0 || !Guid.TryParseExact(options[0], "N", out _)))
        throw new ArgumentException("Expected the grant ID from --list-viewers");
    string? grant = revoke ? options[0] : null;
    if (revoke) options = options[1..];
    var config = WebApplication.CreateBuilder(options).Configuration;
    var database = Path.GetFullPath(config["Directory:Database"] ?? "rendezvous.db");
    using var store = new ViewerAccessStore(database, TimeProvider.System);
    if (args[0] is "--init-admin" or "--reset-admin")
        Console.WriteLine(store.Bootstrap(args[0] == "--reset-admin"));
    else if (grant is not null)
    {
        if (!store.Revoke(grant)) throw new InvalidOperationException("Active Viewer grant not found");
        Console.WriteLine("Viewer grant revoked");
    }
    else if (args[0] == "--list-viewers")
    {
        foreach (var item in store.Active())
            Console.WriteLine($"{item.Id}  {item.Issued:O}  {item.Fingerprint}");
    }
    else Console.WriteLine(store.Issue());
    return;
}
await DirectoryServer.Create(args).RunAsync();

namespace RelaxDesk.Rendezvous
{
    internal static class DirectoryServer
    {
        public static WebApplication Create(string[] args, TimeProvider? time = null)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = 4096;
                options.Limits.MaxConcurrentConnections = 512;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            });
            string databasePath = Path.GetFullPath(builder.Configuration["Directory:Database"] ?? "rendezvous.db");
            var limits = RelayLimits.Read(builder.Configuration);
            builder.Services.AddSingleton(limits);
            if (limits.Udp is not null) builder.Services.AddHostedService<RelayUdpService>();
            builder.Services.AddSingleton<GuestSignalBroker>();
            builder.Services.AddSingleton<AccessPolicies>();
            builder.Services.AddSingleton(_ => new ViewerAccessStore(databasePath, time ?? TimeProvider.System));
            builder.Services.AddHostedService<ViewerRevocationMonitor>();
            builder.Services.AddSingleton(_ => new DeviceRegistry(databasePath));
            builder.Services.AddSingleton(services => new RelayBroker(time ?? TimeProvider.System, services.GetRequiredService<RelayLimits>()));
            builder.Services.AddSingleton(services => new DeviceDirectory(services.GetRequiredService<DeviceRegistry>(),
                time ?? TimeProvider.System, services.GetRequiredService<RelayBroker>()));
            builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                // Hash into a fixed collection so source address churn cannot create unbounded state.
                options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                    PartitionedRateLimiter.Create<HttpContext, int>(_ => Window(0, 256)),
                    PartitionedRateLimiter.Create<HttpContext, int>(context =>
                    {
                        var address = context.Connection.RemoteIpAddress;
                        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
                        return Window((address?.GetHashCode() ?? 0) & 255, 64);
                    }));
            });
            var app = builder.Build();
            _ = app.Services.GetRequiredService<DeviceDirectory>();
            app.Use(async (context, next) =>
            {
                if (!context.Request.IsHttps)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                await next(context);
            });
            app.UseRateLimiter();
            AdminEndpoints.Map(app);
            RelayEndpoints.Map(app);
            if (limits.Udp is not null) RelayUdpService.Map(app);
            GuestSignalBroker.Map(app);
            app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
            app.MapGet("/v1/directory", (DeviceDirectory directory) => new DeviceDirectoryServer(directory.ServerId, SignInRelay: true));
            app.MapPost(ViewerAccess.RoutePath, (HttpContext context, DeviceDirectory directory,
                AccessPolicies policies, ViewerAccessStore access) =>
            {
                // This hint never grants a session. The session endpoint independently validates every reservation.
                var mode = policies.Current;
                bool directOnly = mode == AccessMode.P2POnly;
                if (mode == AccessMode.Mixed)
                {
                    bool authorized = access.Authorize(context, directory.ServerId, ViewerAccess.RoutePath, "", "");
                    if (context.Response.Headers.ContainsKey(ViewerAccess.ChallengeHeader)) return Results.Unauthorized();
                    directOnly = !authorized;
                }
                return Results.Ok(new ViewerRoute(directory.ServerId, directOnly));
            });
            app.MapPost("/v1/directory/challenge", (DeviceDirectoryChallengeRequest request, DeviceDirectory directory) =>
                directory.Challenge(request) is { } challenge ? Results.Ok(challenge) : Results.BadRequest());
            app.MapPost("/v1/directory/proof", (DeviceDirectoryProof request, DeviceDirectory directory) =>
                directory.Complete(request, out bool conflict) is { } registration ? Results.Ok(registration) :
                    conflict ? Results.Conflict() : Results.Unauthorized());
            app.MapPost(ViewerAccess.RedeemPath, (ViewerRedemption request, HttpContext context,
                DeviceDirectory directory, ViewerAccessStore access) =>
                request.Code is not null && access.Authorize(context, directory.ServerId, ViewerAccess.RedeemPath, request.Code)
                    ? Results.NoContent() : Results.Unauthorized());
            app.MapPost(ViewerAccess.StatusPath, (HttpContext context, DeviceDirectory directory, ViewerAccessStore access) =>
                access.ViewerStatus(context, directory.ServerId) is { } state
                    ? Results.Ok(new ViewerStatusResult(directory.ServerId, state switch
                    {
                        ViewerAccessState.Active => "active",
                        ViewerAccessState.Revoked => "revoked",
                        _ => "inactive"
                    }))
                    : Results.Unauthorized());
            app.MapPost(ViewerAccess.LookupPath, (DeviceDirectoryLookup request, DeviceDirectory directory,
                HttpContext context, ViewerAccessStore access, GuestSignalBroker guests, AccessPolicies policies) =>
            {
                if (policies.Current != AccessMode.Public &&
                    !guests.AcceptsGuest(request.DeviceId) &&
                    !access.Authorize(context, directory.ServerId, ViewerAccess.LookupPath, request.DeviceId))
                    return Results.Unauthorized();
                return DeviceDirectoryProtocol.IsDeviceId(request.DeviceId)
                    ? Results.Ok(new DeviceDirectoryLookupResult(directory.ServerId, directory.Lookup(request.DeviceId)))
                    : Results.BadRequest();
            });
            return app;
        }

        private static RateLimitPartition<int> Window(int partition, int requests) =>
            RateLimitPartition.GetFixedWindowLimiter(partition, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = requests,
                Window = TimeSpan.FromSeconds(1),
                QueueLimit = 0
            });
    }
}
