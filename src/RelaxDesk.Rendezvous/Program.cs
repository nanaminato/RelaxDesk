using System.Threading.RateLimiting;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Rendezvous;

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
            builder.Services.AddSingleton(RelayLimits.Read(builder.Configuration));
            builder.Services.AddSingleton<GuestSignalBroker>();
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
            RelayEndpoints.Map(app);
            GuestSignalBroker.Map(app);
            app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
            app.MapGet("/v1/directory", (DeviceDirectory directory) => new DeviceDirectoryServer(directory.ServerId));
            app.MapPost("/v1/directory/challenge", (DeviceDirectoryChallengeRequest request, DeviceDirectory directory) =>
                directory.Challenge(request) is { } challenge ? Results.Ok(challenge) : Results.BadRequest());
            app.MapPost("/v1/directory/proof", (DeviceDirectoryProof request, DeviceDirectory directory) =>
                directory.Complete(request) is { } registration ? Results.Ok(registration) : Results.Unauthorized());
            app.MapPost("/v1/directory/lookup", (DeviceDirectoryLookup request, DeviceDirectory directory) =>
                DeviceDirectoryProtocol.IsDeviceId(request.DeviceId)
                    ? Results.Ok(new DeviceDirectoryLookupResult(directory.ServerId, directory.Lookup(request.DeviceId)))
                    : Results.BadRequest());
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
