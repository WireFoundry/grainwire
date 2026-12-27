using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using MQTTnet;

namespace GrainWire.Tests;

/// <summary>
/// The heist sample's server when as many play as it takes. Anyone can make up a secret, so only a limit for all
/// players together holds.
/// </summary>
public sealed class NightjarFullServerTests(NightjarFullServerTests.SmallServer server) : IClassFixture<NightjarFullServerTests.SmallServer>
{
    [Fact]
    public async Task A_player_who_finds_the_server_full_is_refused_and_gets_in_once_another_has_left()
    {
        TestClient first = await ConnectAsync();
        await using TestClient second = await ConnectAsync();

        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(ConnectAsync);
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, refused.Code);

        await first.DisposeAsync();
        await using TestClient third = await ConnectOnceThereIsRoomAsync();
    }

    private Task<TestClient> ConnectAsync()
    {
        string secret = Guid.NewGuid().ToString("N");
        return TestClient.ConnectAsync(server.MqttUrl, "player", null, options => options.WithCredentials("player", secret));
    }

    /// <summary>The server notices a moment later that a connection has ended.</summary>
    private async Task<TestClient> ConnectOnceThereIsRoomAsync()
    {
        using CancellationTokenSource bound = new(TimeSpan.FromSeconds(15));
        while (true)
        {
            try
            {
                return await ConnectAsync();
            }
            catch (ConnectRefusedException)
            {
                await Task.Delay(50, bound.Token);
            }
        }
    }

    /// <summary>The server of the sample, for two players.</summary>
    public sealed class SmallServer : NightjarServerFixture
    {
        protected override void Configure(WebApplicationBuilder builder) =>
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Nightjar:MaxConnections"] = "2" });
    }
}
