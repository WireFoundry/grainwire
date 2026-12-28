using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;

namespace NightjarSample.Server;

/// <summary>
/// Limits on the connections to the gateway, before it knows who a player is. A connection is one long request, so a limit
/// on requests at once is a limit on connections. Nobody waits for a place: a visitor beyond a limit is refused.
/// </summary>
public static class ConnectionLimits
{
    /// <summary>What an endpoint has in its metadata when the limits are for it. The page is not limited.</summary>
    public static readonly object Applies = new Mark();

    /// <summary>
    /// How many connections may be open beyond those of the players the server takes. They are for players whom the
    /// gateway tells that the server is full.
    /// </summary>
    private const int Spare = 100;

    /// <summary>
    /// Three limits, and a connection has to pass them all: how many are open from everywhere, how many from one
    /// address, and how many that address has opened lately.
    /// </summary>
    /// <remarks>
    /// Each limiter here makes and disposes its own part for an address, so an address that has gone quiet leaves nothing
    /// behind. One made with <c>RateLimiter.CreateChained</c> for an address would not dispose the limiters in it, and the
    /// timer of a token bucket would keep it in memory for good.
    /// </remarks>
    public static PartitionedRateLimiter<HttpContext> Create(int maxConnections, int perAddress)
    {
        // The gateway counts a connection once it knows the player. This counts every open one, so that those who never
        // say who they are cannot fill the memory.
        PartitionedRateLimiter<HttpContext> all = ForConnections(_ => IPAddress.Any, everyone =>
            RateLimitPartition.GetConcurrencyLimiter(everyone, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = maxConnections + Spare,
                QueueLimit = 0,
            }));

        // One visitor with a thousand secrets would take every place.
        PartitionedRateLimiter<HttpContext> open = ForConnections(NetworkOf, network =>
            RateLimitPartition.GetConcurrencyLimiter(network, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = perAddress,
                QueueLimit = 0,
            }));

        // For who comes and goes: a heist stays for the grace period after its players. It comes last, because what it
        // has counted stays counted, also when another limit refuses.
        PartitionedRateLimiter<HttpContext> opened = ForConnections(NetworkOf, network =>
            RateLimitPartition.GetTokenBucketLimiter(network, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 2 * perAddress,
                TokensPerPeriod = perAddress,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

        return PartitionedRateLimiter.CreateChained(all, open, opened);
    }

    private static PartitionedRateLimiter<HttpContext> ForConnections(
        Func<HttpContext, IPAddress> keyOf, Func<IPAddress, RateLimitPartition<IPAddress>> limit) =>
        PartitionedRateLimiter.Create<HttpContext, IPAddress>(context =>
            context.GetEndpoint()?.Metadata.GetMetadata<Mark>() is null
                ? RateLimitPartition.GetNoLimiter(IPAddress.None)
                : limit(keyOf(context)));

    /// <summary>
    /// What counts as one visitor: an IPv4 address, or the /56 network of an IPv6 address, which is what a provider
    /// commonly gives one home.
    /// </summary>
    private static IPAddress NetworkOf(HttpContext context)
    {
        IPAddress address = context.Connection.RemoteIpAddress ?? IPAddress.Any;
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        byte[] bytes = address.GetAddressBytes();
        bytes.AsSpan(7).Clear();
        return new IPAddress(bytes);
    }

    private sealed class Mark;
}
