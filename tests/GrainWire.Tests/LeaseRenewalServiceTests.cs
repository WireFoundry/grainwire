using GrainWire.Server;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>What the gateway's lease renewal logs, and that only the host's stop ends it.</summary>
[Collection(GatewayCollection.Name)]
public class LeaseRenewalServiceTests(GatewayClusterFixture fixture)
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private readonly LogCapture _log = new("GrainWire.Server");

    private LeaseRenewalService Service(Func<CancellationToken, Task> renew) => new(
        fixture.NodeA.App.Services.GetRequiredService<Gateway>(), new GrainWireGatewayOptions { LeaseRenewInterval = TimeSpan.FromMilliseconds(10) },
        new LoggerFactory([_log]).CreateLogger<LeaseRenewalService>())
    {
        Renew = renew,
    };

    [Fact]
    public async Task A_server_that_stops_normally_logs_no_error()
    {
        TestNode node = await TestNode.StartSiloWithGateway(new TestClusterInfo(), primary: true, services: _log.AddTo);
        await using (TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice"))
        {
            await alice.Join(Rooms.New("counter").ToString());
            await node.App.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }

        await node.DisposeAsync();

        Assert.DoesNotContain(_log.Entries(), entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_stop_in_the_middle_of_a_round_logs_nothing()
    {
        TaskCompletionSource begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using LeaseRenewalService service = Service(async token =>
        {
            begun.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        await service.StartAsync(CancellationToken.None);
        await begun.Task.WaitAsync(s_limit);

        await service.StopAsync(CancellationToken.None).WaitAsync(s_limit);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);   // set by StartAsync
        Assert.Empty(_log.Entries());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_that_fails_is_logged_and_the_next_one_runs(bool canceled)
    {
        Exception failure = canceled ? new TaskCanceledException("Not the host's stop.") : new InvalidOperationException("Broken.");
        int rounds = 0;
        using LeaseRenewalService service = Service(_ => ++rounds == 1 ? Task.FromException(failure) : Task.CompletedTask);
        await service.StartAsync(CancellationToken.None);

        await Until(() => Volatile.Read(ref rounds) >= 3, "the rounds after the one that failed");

        await service.StopAsync(CancellationToken.None).WaitAsync(s_limit);
        LogEntry entry = Assert.Single(_log.Entries());
        Assert.Equal((LogLevel.Error, "Lease renewal failed.", failure), (entry.Level, entry.Message, entry.Exception));
    }
}
