using GrainWire.Server.Internal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GrainWire.Server;

/// <summary>Renews the leases of the gateway's rooms on every tick, until the host stops.</summary>
internal sealed class LeaseRenewalService(Gateway gateway, GrainWireGatewayOptions options, ILogger<LeaseRenewalService> log) : BackgroundService
{
    /// <summary>Test hook: one round of renewals.</summary>
    internal Func<CancellationToken, Task> Renew { get; init; } = gateway.RenewLeasesAsync;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(options.LeaseRenewInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await Renew(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // A cancellation that is not the host's stop is a failure like any other, and the next round tries again.
                    log.LogError(ex, "Lease renewal failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: the normal end.
        }
    }
}
