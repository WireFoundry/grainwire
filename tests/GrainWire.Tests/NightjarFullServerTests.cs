using System.Text.Json;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using MQTTnet;

namespace GrainWire.Tests;

/// <summary>
/// The heist sample's server when as many play as it takes. Anyone can make up a secret, so only limits for all players
/// together hold.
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

    [Fact]
    public async Task A_heist_more_than_the_server_takes_is_denied_until_another_is_over()
    {
        await using TestClient first = await ConnectOnceThereIsRoomAsync();
        await using TestClient second = await ConnectOnceThereIsRoomAsync();
        (string one, string two) = (NewHeist(), NewHeist());
        await CreateOnceThereIsRoomAsync(first, one);

        // The place is not for the connection but for the heist, and the denied one has taken none.
        Assert.Equal("create-denied", (await second.Join(two, create: true)).Code());
        Assert.Equal("create-denied", (await second.Join(two, create: true)).Code());

        Assert.Equal("ok", (await first.Request(one, "sys/leave")).Status());
        await CreateOnceThereIsRoomAsync(second, two);
        Assert.Equal("create-denied", (await first.Join(NewHeist(), create: true)).Code());
    }

    [Fact]
    public async Task A_connection_is_in_one_heist_at_a_time_and_can_make_the_next_as_soon_as_the_first_is_over()
    {
        await using TestClient agent = await ConnectOnceThereIsRoomAsync();
        await using TestClient hacker = await ConnectOnceThereIsRoomAsync();
        string heist = NewHeist();
        await CreateOnceThereIsRoomAsync(agent, heist);
        Assert.Equal("ok", (await hacker.Join(heist)).Status());
        Assert.Equal("too-many-rooms", (await agent.Join(NewHeist(), create: true)).Code());

        // The hacker leaves, which ends the heist for the agent.
        Assert.Equal("ok", (await hacker.Request(heist, "sys/leave")).Status());
        await agent.WaitForType(heist, "$closed");
        await CreateOnceThereIsRoomAsync(agent, NewHeist());
    }

    private static string NewHeist() => "nightjar/" + Guid.NewGuid().ToString("N");

    /// <summary>A heist that is over leaves the server's memory a moment later. Nothing but its place may stop the next.</summary>
    private static async Task CreateOnceThereIsRoomAsync(TestClient client, string room)
    {
        using CancellationTokenSource bound = new(TimeSpan.FromSeconds(15));
        while (true)
        {
            JsonElement reply = await client.Join(room, create: true);
            if (reply.Status() == "ok")
            {
                return;
            }

            Assert.Equal("create-denied", reply.Code());
            await Task.Delay(300, bound.Token); // A player may try to make ten rooms a minute.
        }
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

    /// <summary>The server of the sample, for two players and one heist.</summary>
    public sealed class SmallServer : NightjarServerFixture
    {
        protected override void Configure(WebApplicationBuilder builder) =>
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Nightjar:MaxConnections"] = "2",
                ["Nightjar:MaxHeists"] = "1",
            });
    }
}
