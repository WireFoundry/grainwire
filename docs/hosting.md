# Hosting

GrainWire has two parts that can run together or apart:

- **Room grains** run in Orleans silos.
- **The gateway** accepts MQTT connections over WebSockets and talks to the room grains.

Your room code is the same in every setup below.

## One process (the default)

The gateway runs inside the silo. This is what the getting-started guide and the chess sample use.

```csharp
builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();   // or any Orleans clustering provider
    silo.AddGrainWire();
});
builder.Services.AddGrainWireGateway();

var app = builder.Build();
app.MapGrainWire();                  // ws(s)://host/mqtt
app.Run();
```

`MapGrainWire` adds the WebSocket middleware itself. Only an app that calls `UseEndpoints`
explicitly has to call `MapGrainWire` before it. To add conventions to the gateway's endpoint, such
as a rate limiter for how fast clients connect, CORS or an authorization policy, pass a callback:
`app.MapGrainWire(endpoint => endpoint.RequireRateLimiting("mqtt-connects"))`. See
[Security](security.md#limits) for the gateway's limits.

## Several of those

Run the same app on more servers, with a real Orleans clustering provider (Azure Table, ADO.NET,
Redis, Kubernetes and so on), behind a load balancer that supports WebSockets.

A player's connection is on one server and their room's grain may be on another. GrainWire
handles that. No sticky sessions are needed: a client that reconnects to a different server
joins again and gets a snapshot.

## Separate gateways

Run the gateway in its own processes, as Orleans clients. Connections and room logic then scale
separately, and restarting a silo does not drop anyone's WebSocket.

The silo hosts (no MQTT endpoint):

```csharp
builder.UseOrleans(silo =>
{
    silo.UseAzureStorageClustering(...);
    silo.AddGrainWire();
});
```

The gateway hosts:

```csharp
builder.UseOrleansClient(client =>
{
    client.UseAzureStorageClustering(...);
    client.AddGrainWireClient();
});
builder.Services.AddGrainWireGateway();

var app = builder.Build();
app.MapGrainWire();
app.Run();
```

The gateway processes do not need your room classes. They only pass messages along. Give every
gateway the same options, `UserChannels` above all: a client that reconnects through a gateway
without user channels loses its channel until it reconnects through one that has them
([A channel for each user](rooms.md#a-channel-for-each-user)). `MessagePack` is more forgiving: a
client that asked for MessagePack and reconnects through a gateway that does not offer it carries on
in JSON, so it can be turned on one gateway at a time. Give every silo and gateway the same
`GrainWireLogOptions` too, so that their log lines name one room by the same value
([Logs](security.md#logs)).
`AddGrainWireClient` is in the `GrainWire` namespace (package `GrainWire.Abstractions`). It also
registers `IRoomCommands` and `IRoomEvents`, so any app that is an Orleans client, with or without a gateway, can send
rooms commands ([Commands from the server](rooms.md#commands-from-the-server)) and hear what they tell server code
([Events for server code](rooms.md#events-for-server-code)).

## The dashboard

The [dashboard](dashboard.md) (package `GrainWire.Dashboard`) is a live page of the active rooms. It runs in a host
that is a silo or an Orleans client of the cluster, and asks every silo that hosts rooms. Each of those silos needs
`AddGrainWire()`, and nothing more: a silo without it serves its rooms, but the dashboard shows it as one that did not
answer.

```csharp
builder.Services.AddGrainWireDashboard();

var app = builder.Build();
app.MapGrainWireDashboard("/grainwire").RequireAuthorization("staff");
```

Outside Development it answers `403` until its endpoints require authorization, or the page is protected in another
way: see [Who may open it](dashboard.md#who-may-open-it). It shows all of a room's state, private messages included,
unless the room overrides `GetInspectedState()`
([It shows all of a room's state](dashboard.md#it-shows-all-of-a-rooms-state)).

- **One process.** Add it to the app above. It asks its own silo and any others.
- **Several of those.** Any of the servers can map it, and each one asks every silo. Each keeps its own answers for
  a second, so viewers of one server share them and viewers of different servers do not.
- **Separate gateways.** Map it in a gateway host, or in a host of its own that is an Orleans client
  (`UseOrleansClient` with `AddGrainWireClient()`) and that only operators can reach. Such a host reaches the
  silos through the ones it is connected to, so a silo that hangs can make others look silent too; the dashboard of a
  silo's host is not affected ([Silos that did not answer](dashboard.md#silos-that-did-not-answer)).
- **A rolling upgrade.** A silo that runs an older version of GrainWire is listed as on an older version, and is not
  asked: the lists and totals are partial, and a room not found is answered `503`, since it may be there. A host that
  is only a client and asks through an older silo may show a healthy silo as one that did not answer. Once every silo
  runs the new version, the page is complete again.

A silo keeps its rooms' problems in memory: when it stops, they are gone, and its rooms leave the list until they
are active again on another silo.

## Metrics

Every host reports [metrics](metrics.md) for the parts it runs, with nothing to turn on. Add the meters of a host
to whatever collects its metrics; a meter the host does not have reports nothing and does no harm.

| Host | Meters |
|---|---|
| One process: a silo with the gateway | `GrainWire` (the rooms), `GrainWire.Server` (the gateway), `MqttWire.Server` (connections, messages and bytes) |
| A silo without a gateway | `GrainWire` |
| A gateway that is only an Orleans client | `GrainWire.Server`, `MqttWire.Server`, and `GrainWire` for the [events its own code listens to](metrics.md#events-for-server-code) |
| Another Orleans client with `AddGrainWireClient()` | `GrainWire`, for the same |
| A player's process on `GrainWire.Client` | `GrainWire.Client` |

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter("GrainWire*")          // GrainWire, GrainWire.Server, GrainWire.Client
        .AddMeter("MqttWire.Server")     // not matched by GrainWire*
        .AddOtlpExporter());
```

With separate gateways, the rooms' numbers are per silo and the connections' are per gateway: sum each over its
hosts. `MqttWire.Server` is the meter of [MqttWire](https://github.com/WireFoundry/mqttwire), which the gateway is built
on; [Metrics](metrics.md#connections-messages-and-bytes-mqttwires-meter) says how to read it in a GrainWire host.

## What happens when a process stops

| What stops | Effect |
|---|---|
| A gateway (or a silo that contains one) | Its clients reconnect to another gateway and get a snapshot. Rooms show them as "reconnecting" in the meantime. A gateway that stops normally closes every connection with reason code `0x8B` (server shutting down), then gives the requests it had already accepted at most 5 seconds in total to finish. What a room was not told by then is repaired by its lease, as when a gateway dies. |
| A silo, persistent rooms | The rooms are re-activated on another silo from their last save. Gateways re-attach their connections within one lease interval (10 s by default) and clients get a snapshot, without reconnecting. |
| A silo, in-memory rooms | Those rooms are lost. Their clients are told. |
| A silo, in-memory rooms on the other silos | Some of them can be lost too. With Orleans' default grain directory, each silo holds the directory's entries of a part of all grains, and Orleans deactivates the grains whose entry was on the silo that stopped, wherever they are. A persistent room starts again from its last save. Give a room type a storage provider when it has to live through a deployment. |
| A silo, [events for server code](rooms.md#events-for-server-code) | The subscriptions to its rooms end: as `Interrupted` for a persistent room, which can be subscribed to again, and as `RoomClosed` for an in-memory one. A process that is a silo is usually told at once. One that is only an Orleans client may find out with its next renewal, within 10 seconds: a silo that stops sends its clients away before its rooms. |
| A silo through which an Orleans client hears those events | The client hears nothing until it next calls the cluster through another silo, which its next renewal does, within 10 seconds. The rooms may be on silos that go on, so the subscriptions can go on too, and what was sent meanwhile is lost without a sign. A process that is a silo itself is not affected. |
| A process that listens to those events | Its subscriptions end as `Disposed` when it stops normally, and the rooms are told. When it dies, the rooms forget it once they have not heard from it for `RoomOptions.LeaseTimeout`, 30 seconds at the latest by default. |

Gateways renew a lease with every room they hold connections in, every 10 seconds
(`LeaseRenewInterval`). A room treats a gateway it has not heard from for 25 seconds
(`RoomOptions.LeaseTimeout`) as gone. Keep the renew interval well under the timeout.

An endpoint that streams [events for server code](rooms.md#events-for-server-code) should also watch
`IHostApplicationLifetime.ApplicationStopping`. ASP.NET Core waits for its open requests before Orleans stops, and only then do
the subscriptions end, so an endless response would hold up the stop until the host's `ShutdownTimeout`.

## Upgrading from an earlier version

Silos and gateways of 0.1.0-preview.1 or 0.1.0-preview.2 can run in one cluster with those of 0.1.0-preview.3 while you replace
them one by one: members, commands and saved rooms work in both directions. `GrainWire.Client` and `@grainwire/client` can be
updated before the servers or after them.

Two things need care while older silos are in the cluster: events for server code when you come from 0.1.0-preview.1, and
the exceptions of a room's own grain methods when you come from either.

### Events for server code, from 0.1.0-preview.1

0.1.0-preview.1 does not know [events for server code](rooms.md#events-for-server-code). They work between 0.1.0-preview.2 and
later versions. **Upgrade every silo of 0.1.0-preview.1 before the first process that subscribes.** Until then:

- `SubscribeAsync` throws an exception from Orleans for a room that is active on an older silo. It does so for a room on a new silo
  too when the call goes through an older one, as an Orleans client's calls do for a part of the rooms.
- A subscription that was confirmed can miss events without a sign, when what the room sends reaches the process through an older
  silo.
- A subscription whose room moves to an older silo ends as `Interrupted`, at the latest once the room's `LeaseTimeout` has passed.
- A call that a process makes right after it has tried to subscribe can wait until its next call: Orleans leaves what follows a
  message it cannot read until more arrives on that connection.

### Exceptions of a room's own grain methods

From 0.1.0-preview.3 on, the caller of a [grain method of your own](rooms.md#calling-the-room-from-elsewhere) gets the exception
the room threw, also in another process. While silos of 0.1.0-preview.2 or earlier are in the cluster:

- A caller on an older silo gets a rejection or an unknown command of a room on a new one as Orleans'
  `UnavailableExceptionFallbackException`, with the message. An older room with `RollbackMode.None` would otherwise trust that
  the rejection of another room has changed nothing in its own state. The other exceptions arrive as what they are, except
  that the `Code` of a `RoomEventsRefusedException` your method lets through is null on a silo of 0.1.0-preview.2.
- A room on an older silo still sends `CodecNotFoundException`, and so does an older silo that passes the exception on.

## Saving rooms

Give a room type a storage provider to make it persistent. Any Orleans grain storage provider
works:

```csharp
silo.AddAzureBlobGrainStorage("games", ...);
silo.AddGrainWire(gw => gw.ConfigureRoom("chess", room => room.StorageProvider = "games"));
```

A persistent room is written after every successful command, so the provider's write latency is
added to every command. See [Rooms](rooms.md#saving).

## Behind a proxy

- Allow WebSocket upgrades on the gateway path (`/mqtt` by default; change it with
  `options.Path`).
- Raise idle timeouts above the MQTT keep-alive (60 seconds in the browser client; 15 seconds
  in the .NET client, where `KeepAlive` changes it), or connections that are merely quiet will
  be cut. The keep-alive is never longer than 60 seconds: the gateway tells a client that asks
  for more, or for none, to use 60. The gateway sends no WebSocket pings of its own.
- Terminate TLS at the proxy or in Kestrel. Clients then connect with `wss://`.
- A header the proxy sets can tell your authenticator who the user is. Trust it only when
  clients cannot reach the gateway past the proxy; see
  [Security](security.md#cookies-headers-and-the-signed-in-user).
