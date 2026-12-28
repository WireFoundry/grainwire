using DeliverySample.Contracts;
using DeliverySample.Server;
using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrainWire.Tests;

/// <summary>
/// Runs the delivery sample's server in this process, on fresh ports, in Development (where the tills' endpoints are
/// mapped) and without the simulated city, so that every step in a test is the test's own. A phone may be gone for a
/// second only. What a test has to do in time (<see cref="GiveTime"/>) has more time than any test takes, so that a pause
/// of the test process changes nothing; a test about a time that runs out shortens it in <see cref="Options"/>.
/// </summary>
public class DeliveryServerFixture : IAsyncLifetime
{
    private static int _names;

    private readonly int _httpPort = Ports.Next();
    private WebApplication? _app;
    private LosingRoomCommands? _rooms;

    /// <summary>The server's WebSocket address for GrainWire connections.</summary>
    public Uri MqttUrl => new($"ws://127.0.0.1:{_httpPort}/mqtt");

    /// <summary>Sends commands to the server's rooms as its own code does.</summary>
    public IRoomCommands Rooms => _rooms!;

    /// <summary>
    /// The settings the server's rooms read each time they set a deadline. A test may change them, and calls
    /// <see cref="GiveTime"/> once it is done.
    /// </summary>
    public DeliveryOptions Options => _app!.Services.GetRequiredService<IOptions<DeliveryOptions>>().Value;

    /// <summary>Gives a shop, a courier and an order without a courier as much time as they have by default.</summary>
    public void GiveTime()
    {
        DeliveryOptions defaults = new();
        Options.ShopSeconds = defaults.ShopSeconds;
        Options.OfferSeconds = defaults.OfferSeconds;
        Options.NoCourierSeconds = defaults.NoCourierSeconds;
    }

    /// <summary>
    /// Gives the courier who is offered a job next this long to take it. The ones after that have the usual time again,
    /// from before the first one hears of the job, so it does not matter when the test goes on.
    /// </summary>
    public void ShortenNextOffer(TimeSpan time) => Options.OfferSeconds = time.TotalSeconds;

    /// <summary>Loses the server's next command with this name on its way to the room, once.</summary>
    public void LoseNext(string command) => _rooms!.LoseNext(command);

    /// <summary>Whether the command <see cref="LoseNext"/> named has been lost by now.</summary>
    public bool HasLost => _rooms!.HasLost;

    /// <summary>A name nobody has used yet on this server, so tests can share it.</summary>
    public static string NewName(string prefix) => prefix + "-" + Interlocked.Increment(ref _names);

    public async Task InitializeAsync()
    {
        // In the arguments, so the host is in Development from the start: the development authenticator refuses to run
        // in Production.
        _app = DeliveryServerHost.Build(["--environment", Environments.Development], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = $"http://127.0.0.1:{_httpPort}",
                ["Orleans:SiloPort"] = Ports.Next().ToString(),
                ["Orleans:GatewayPort"] = Ports.Next().ToString(),
                ["Delivery:Simulate"] = "false",
                ["Delivery:RetrySeconds"] = "0.2",
                ["Delivery:GraceSeconds"] = "1",

                // A kitchen that promises one minute has a second, and two more when it is late.
                ["Delivery:Pace"] = "60",
                ["Delivery:LateSeconds"] = "2",
            });
            Configure(builder);
            builder.Services.AddSingleton<LosingRoomCommands>();
            builder.Services.AddSingleton<IRoomCommands>(services => services.GetRequiredService<LosingRoomCommands>());
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Error);
        });
        _rooms = _app.Services.GetRequiredService<LosingRoomCommands>();
        await _app.StartAsync();
    }

    /// <summary>What a test class changes about the server.</summary>
    protected virtual void Configure(WebApplicationBuilder builder)
    {
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
            try
            {
                await _app.StopAsync(cts.Token);
            }
            catch
            {
                // Stopping timed out: nothing more to do in a test.
            }

            await _app.DisposeAsync();
        }
    }

    /// <summary>The server's HTTP address.</summary>
    public Uri Address => new($"http://127.0.0.1:{_httpPort}");

    /// <summary>A client for the server's HTTP endpoints.</summary>
    public HttpClient Http() => new() { BaseAddress = Address };

    /// <summary>GrainWire's own commands, one of which can get lost as when a silo goes down.</summary>
    private sealed class LosingRoomCommands(IServiceProvider services) : IRoomCommands
    {
        private readonly RoomCommands _inner = ActivatorUtilities.CreateInstance<RoomCommands>(services);
        private readonly DeliveryOptions _options = services.GetRequiredService<IOptions<DeliveryOptions>>().Value;
        private string? _next;

        public bool HasLost => Volatile.Read(ref _next) is null;

        public void LoseNext(string command) => Volatile.Write(ref _next, command);

        public Task<RoomCommandResult> SendAsync(
            RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null, CancellationToken cancellationToken = default) =>
            Loses(name)
                ? Task.FromException<RoomCommandResult>(new TimeoutException("The test lost the command."))
                : _inner.SendAsync(room, name, data, commandId, incarnation, cancellationToken);

        public void Post(RoomAddress room, string name, object? data = null)
        {
            if (!Loses(name))
            {
                _inner.Post(room, name, data);
            }
        }

        public Task<UserNoticeOutcome> SendToUserAsync(PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default)
        {
            if (name == Notices.JobOffered)
            {
                // The order has set this offer's deadline, and sets no other before this returns.
                _options.OfferSeconds = new DeliveryOptions().OfferSeconds;
            }

            return _inner.SendToUserAsync(player, name, data, keep, cancellationToken);
        }

        public void PostToUser(PlayerId player, string name, object? data = null, bool keep = false) => _inner.PostToUser(player, name, data, keep);

        private bool Loses(string name) => Volatile.Read(ref _next) == name && Interlocked.CompareExchange(ref _next, null, name) == name;
    }
}

[CollectionDefinition(Name)]
public sealed class DeliveryServerCollection : ICollectionFixture<DeliveryServerFixture>
{
    public const string Name = "DeliveryServer";
}
