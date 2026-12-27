using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using GrainWire;
using GrainWire.Server;
using Microsoft.AspNetCore.RateLimiting;
using NightjarSample.Server.Heist;

namespace NightjarSample.Server;

/// <summary>
/// Builds the game's server: an Orleans silo with a room for each heist, the GrainWire gateway, and the page.
/// </summary>
public static class NightjarServerHost
{
    /// <summary>
    /// Builds the app. <paramref name="configure"/> runs first, before any setting is read, so a test can change the
    /// configuration. Every setting has a default.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        IConfiguration config = builder.Configuration;
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: config.GetValue("Orleans:SiloPort", 11115),
                gatewayPort: config.GetValue("Orleans:GatewayPort", 30004));

            // No storage provider: a heist lasts minutes, and it ends with its players or with the server.
            silo.AddGrainWire(gw => gw.ConfigureRoom("nightjar", room =>
            {
                room.MaxMembers = 2;

                // How long the heist waits, paused, for a player whose connection is gone.
                room.GracePeriod = TimeSpan.FromSeconds(config.GetValue("Nightjar:GraceSeconds", 60));
            }));
        });

        int maxConnections = config.GetValue("Nightjar:MaxConnections", 1000);
        builder.Services.AddSingleton(new HeistPlaces(config.GetValue("Nightjar:MaxHeists", 500)));

        // Before the gateway, which otherwise brings its own for development, where a player is who they say they are.
        builder.Services.AddSingleton<IConnectionAuthenticator, SeatAuthenticator>();
        builder.Services.AddGrainWireGateway(gateway =>
        {
            // The page is in one heist at a time.
            gateway.MaxRoomsPerConnection = 1;

            // Anyone can make up a secret, so the limits for each player hold nobody back: these two are for all of them
            // together. A new player who finds the server full is told so, and those who play are not disturbed.
            gateway.MaxConnections = maxConnections;
            gateway.MaxTotalOutgoingBytes = config.GetValue("Nightjar:MaxTotalOutgoingBytes", 64L * 1024 * 1024);
        });

        // One visitor with a thousand secrets would take every place. A connection is one long request, so a limit on
        // requests at once is a limit on connections. The second limit is for who comes and goes: a heist stays for the
        // grace period after its players. Nobody waits for a place: a visitor beyond a limit is refused.
        int perAddress = config.GetValue("Nightjar:MaxConnectionsPerAddress", 50);
        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(PerAddress, context => RateLimitPartition.Get(
                NetworkOf(context.Connection.RemoteIpAddress),
                _ => RateLimiter.CreateChained(
                    new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = perAddress, QueueLimit = 0 }),
                    new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = 2 * perAddress,
                        TokensPerPeriod = perAddress,
                        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }))));

            // The gateway counts a connection once it knows the player. This counts every open one, from all addresses
            // together, so that those who never say who they are cannot fill the memory. The spare ones are for
            // players whom the gateway tells that the server is full.
            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, bool>(context =>
                context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>() is null
                    ? RateLimitPartition.GetNoLimiter(false)
                    : RateLimitPartition.GetConcurrencyLimiter(true, _ => new ConcurrencyLimiterOptions
                    {
                        PermitLimit = maxConnections + SpareConnections,
                        QueueLimit = 0,
                    }));
        });

        WebApplication app = builder.Build();

        // There is no dashboard here, as the other samples have in Development: it shows a room's whole state, and so
        // the codes to whoever opens it.
        app.UseDefaultFiles();
        // A browser asks each time whether its copy is still the newest: an old page and a new server do not understand
        // each other. Without this header it may use the copy without asking.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
        });
        app.UseRateLimiter();
        app.MapGrainWire(endpoint => endpoint.RequireRateLimiting(PerAddress));
        if (!app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists)
        {
            // A fresh clone has no page yet, and an empty browser window does not say so.
            app.Logger.LogWarning("{Help}", NoPage);
            app.MapGet("/", () => Results.Text(NoPage, statusCode: StatusCodes.Status503ServiceUnavailable));
        }

        return app;
    }

    private const string PerAddress = "per-address";

    /// <summary>How many connections may be open beyond <c>Nightjar:MaxConnections</c>, all without a player.</summary>
    private const int SpareConnections = 100;

    /// <summary>
    /// What counts as one visitor: an IPv4 address, or the /64 network of an IPv6 address, all of which one household has.
    /// </summary>
    private static IPAddress NetworkOf(IPAddress? address)
    {
        if (address is null)
        {
            return IPAddress.None;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        byte[] bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private const string NoPage = """
        The page of the heist has not been built yet. Stop the server, run these two lines in the repository's root
        (they need Node.js), and start it again:

          (cd clients/ts && npm ci && npm run build)
          (cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run build)

        """;
}
