using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace GrainWire.Tests;

/// <summary>
/// The heist sample's server behind a proxy, as it runs in public: one visitor cannot take all the places, whatever
/// secrets they make up. The proxy says in <c>X-Forwarded-For</c> who the visitor is.
/// </summary>
public sealed class NightjarAddressLimitTests(NightjarAddressLimitTests.ProxiedServer server) : IClassFixture<NightjarAddressLimitTests.ProxiedServer>
{
    [Fact]
    public async Task One_address_gets_two_connections_and_another_address_still_gets_in()
    {
        using ClientWebSocket first = await OpenAsync("203.0.113.7");
        using ClientWebSocket second = await OpenAsync("203.0.113.7");

        Assert.Equal(HttpStatusCode.TooManyRequests, await RefusalOf("203.0.113.7"));
        using ClientWebSocket other = await OpenAsync("203.0.113.8");

        // A visitor who writes the header is not believed: the proxy adds the address it saw, and only that counts.
        Assert.Equal(HttpStatusCode.TooManyRequests, await RefusalOf("198.51.100.1, 203.0.113.7"));

        first.Abort();
        using ClientWebSocket next = await OpenOnceThereIsRoomAsync("203.0.113.7");
    }

    [Fact]
    public async Task The_addresses_of_one_ipv6_network_count_as_one()
    {
        using ClientWebSocket first = await OpenAsync("2001:db8:1:2::1");
        using ClientWebSocket second = await OpenAsync("2001:db8:1:2:aaaa::2");

        Assert.Equal(HttpStatusCode.TooManyRequests, await RefusalOf("2001:db8:1:2:bbbb::3"));
        using ClientWebSocket neighbour = await OpenAsync("2001:db8:1:3::1");
    }

    [Fact]
    public async Task Who_comes_and_goes_is_refused_after_four_connections_although_none_is_open()
    {
        for (int i = 0; i < 4; i++)
        {
            (await OpenOnceThereIsRoomAsync("192.0.2.1")).Dispose();
        }

        // Long enough for the server to notice that the last one has ended: from then on only the count can refuse.
        using CancellationTokenSource bound = new(TimeSpan.FromSeconds(2));
        while (!bound.IsCancellationRequested)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await RefusalOf("192.0.2.1"));
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Connections_that_never_say_who_they_are_are_limited_over_all_addresses_together()
    {
        await using SilentServer small = new();
        await small.InitializeAsync();
        List<ClientWebSocket> silent = [];
        try
        {
            // One player and a hundred spare ones, each from an address of its own.
            for (int i = 0; i < 101; i++)
            {
                silent.Add(await OpenAsync($"203.0.113.{i}", small.MqttUrl));
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, await RefusalOf("198.51.100.1", small.MqttUrl));
            using HttpClient browser = new();
            using HttpResponseMessage page = await browser.GetAsync(small.PageUrl);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, page.StatusCode);

            silent[0].Abort();
            (await OpenOnceThereIsRoomAsync("198.51.100.1", small.MqttUrl)).Dispose();
        }
        finally
        {
            silent.ForEach(socket => socket.Dispose());
        }
    }

    private async Task<ClientWebSocket> OpenAsync(string address, string? url = null)
    {
        ClientWebSocket socket = new();
        try
        {
            await ConnectAsync(socket, address, url);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<HttpStatusCode> RefusalOf(string address, string? url = null)
    {
        using ClientWebSocket socket = new();
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(socket, address, url));
        return socket.HttpStatusCode;
    }

    private async Task ConnectAsync(ClientWebSocket socket, string address, string? url)
    {
        socket.Options.AddSubProtocol("mqtt");
        socket.Options.SetRequestHeader("X-Forwarded-For", address);
        socket.Options.CollectHttpResponseDetails = true;
        using CancellationTokenSource bound = new(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(new Uri(url ?? server.MqttUrl), bound.Token);
    }

    /// <summary>The server notices a moment later that a connection has ended.</summary>
    private async Task<ClientWebSocket> OpenOnceThereIsRoomAsync(string address, string? url = null)
    {
        using CancellationTokenSource bound = new(TimeSpan.FromSeconds(15));
        while (true)
        {
            try
            {
                return await OpenAsync(address, url);
            }
            catch (WebSocketException)
            {
                await Task.Delay(50, bound.Token);
            }
        }
    }

    /// <summary>The server of the sample, for two connections from each address.</summary>
    public sealed class ProxiedServer : NightjarServerFixture
    {
        protected override string[] Arguments => ["--ForwardedHeaders_Enabled", "true"];

        protected override void Configure(WebApplicationBuilder builder) =>
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Nightjar:MaxConnectionsPerAddress"] = "2" });
    }

    /// <summary>The server of the sample, for one player.</summary>
    private sealed class SilentServer : NightjarServerFixture
    {
        protected override string[] Arguments => ["--ForwardedHeaders_Enabled", "true"];

        protected override void Configure(WebApplicationBuilder builder) =>
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Nightjar:MaxConnections"] = "1" });
    }
}
