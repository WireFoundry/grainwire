using System.Globalization;
using System.Net;
using GrainWire;
using GrainWire.Server;
using GrainWire.Tests.Support;
using Orleans.Configuration;

// A silo with a gateway on the published packages of 0.1.0-preview.1, for the tests of a cluster that is upgraded
// (RoomEventUpgradeTests), which start it as a process of its own: one process cannot hold two versions of an assembly.
// It joins the cluster of the test's silo, prints "ready" and its address in the cluster, and stops when its standard input
// ends, as it does when the test's process is gone.

int Port(string name) => int.Parse(Argument(name), CultureInfo.InvariantCulture);
string Argument(string name) => args[Array.IndexOf(args, name) + 1];

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{Port("--http-port")}");
builder.UseOrleans(silo =>
{
    string cluster = Argument("--cluster");
    silo.UseLocalhostClustering(Port("--silo-port"), Port("--gateway-port"), new IPEndPoint(IPAddress.Loopback, Port("--primary-port")), cluster, cluster);
    silo.Configure<ClusterMembershipOptions>(o => o.TableRefreshTimeout = TimeSpan.FromSeconds(1));
    silo.AddGrainWire(gw => UpgradeRoom.Configure(gw, Argument("--storage")));
});
builder.Services.AddGrainWireGateway();

WebApplication app = builder.Build();
app.MapGrainWire();

// A command from server code of this version.
app.MapPost("/add/{id}/{by:int}", async (string id, int by, IRoomCommands rooms) =>
    (await rooms.SendAsync(new RoomAddress(UpgradeRoom.Type, id), "add", by)).Status.ToString());

// A call of the room's own grain method from this version. It answers the exception that the caller gets.
app.MapPost("/fail/{id}/{how}", async (string id, string how, IGrainFactory grains) =>
{
    try
    {
        await grains.GetGrain<IUpgradeRoom>(new RoomAddress(UpgradeRoom.Type, id).ToGrainId()).Fail(how);
        return "";
    }
    catch (Exception ex)
    {
        return $"{ex.GetType().Name}: {ex.Message}";
    }
});

await app.StartAsync();
Console.WriteLine("ready " + app.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress.ToParsableString());
await Console.In.ReadToEndAsync();
await app.StopAsync();
