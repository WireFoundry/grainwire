using System.Net;
using Orleans.Messaging;

namespace GrainWire.Tests.Support;

/// <summary>
/// The silos through which an Orleans client reaches its cluster, which a test can change while the client runs. Registered
/// as the client's <see cref="IGatewayListProvider"/>. The client asks again every
/// <c>GatewayOptions.GatewayListRefreshPeriod</c>.
/// </summary>
/// <param name="port">The gateway port of the only silo the client knows at first.</param>
internal sealed class ChangingGateways(int port) : IGatewayListProvider
{
    private volatile int[] _ports = [port];
    private int _asked;

    /// <summary>How often the client has asked.</summary>
    public int Asked => Volatile.Read(ref _asked);

    /// <inheritdoc />
    public TimeSpan MaxStaleness => TimeSpan.FromMilliseconds(200);

    /// <inheritdoc />
    public bool IsUpdatable => true;

    /// <summary>Adds a silo. The client knows it once it has asked again.</summary>
    /// <param name="gatewayPort">The silo's gateway port.</param>
    public void Add(int gatewayPort) => _ports = [.. _ports, gatewayPort];

    /// <inheritdoc />
    public Task InitializeGatewayListProvider() => Task.CompletedTask;

    /// <inheritdoc />
    public Task<IList<Uri>> GetGateways()
    {
        IList<Uri> gateways = [.. _ports.Select(static port => new IPEndPoint(IPAddress.Loopback, port).ToGatewayUri())];
        Interlocked.Increment(ref _asked);
        return Task.FromResult(gateways);
    }
}
