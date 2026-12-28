using System.Collections.Concurrent;
using GrainWire.Client;

namespace GrainWire.Tests.Client;

/// <summary>
/// What the .NET client makes of a refusal, against a scripted server (<see cref="ScriptedGateway"/>): of a command that
/// was sent more than once, of a command for a room that was created again, and because of a limit that passes.
/// </summary>
public sealed class ClientRefusalTests : IAsyncLifetime
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_soon = TimeSpan.FromMilliseconds(200);
    private readonly List<GrainWireClient> _clients = [];
    private ScriptedGateway _gateway = null!;

    public async Task InitializeAsync() => _gateway = await ScriptedGateway.StartAsync();

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }

        await _gateway.DisposeAsync();
    }

    private sealed record Counter(int Value);

    /// <summary>
    /// The server refuses with the first six before it looks whether it knows the command id, and with the others after it.
    /// </summary>
    public static TheoryData<string> Refusals =>
        ["room-not-found", "stale-room", "not-member", "forbidden", "unknown-command", "unknown-room-type", "nope", "handler-error", "not-committed"];

    public static TheoryData<string> Limits => ["rate-limited", "too-many-requests"];

    /// <summary>A client in the scripted room. Only its commands are sent again on a timer, when a test asks for it.</summary>
    private async Task<(GrainWireClient Client, Room<Counter> Room)> Join(TimeSpan? retryInterval = null, TimeSpan? requestTimeout = null)
    {
        GrainWireClient client = await Connect(retryInterval, requestTimeout);
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        return (client, await joining.WaitAsync(s_patience));
    }

    private async Task<GrainWireClient> Connect(TimeSpan? retryInterval = null, TimeSpan? requestTimeout = null)
    {
        GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
        {
            Url = _gateway.Url,
            Username = "alice",
            SyncInterval = TimeSpan.FromMinutes(5),
            RetryInterval = retryInterval ?? TimeSpan.FromMinutes(5),
            RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20),
            ReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        });
        _clients.Add(client);
        return client;
    }

    /// <summary>Ends the connection. The client joins again, and the room is as it was.</summary>
    private async Task Reconnect(GrainWireClient client)
    {
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
    }

    private Task Refuse(GrainWireClient client, Published request, string code)
    {
        bool isRejected = code is "nope" or "forbidden" or "rate-limited" or "too-many-requests";
        return _gateway.Reply(client.ClientId, request.CommandId, isRejected ? "rejected" : "error", code);
    }

    /// <summary>
    /// Refuses one copy of a command that was sent at least twice. The client sends no more of them then, since the reply
    /// to another is on its way.
    /// </summary>
    /// <returns>The command, and how many copies are left without a reply.</returns>
    private async Task<(Published Command, int Left)> RefuseOneCopy(GrainWireClient client, string code)
    {
        await _gateway.Next("cmd/add");
        Published command = await _gateway.Next("cmd/add");
        await Refuse(client, command, code);

        // The one the retry timer may have sent before the refusal was there.
        await Task.Delay(2 * s_soon);
        int copies = Copies(command);
        await Task.Delay(3 * s_soon);
        Assert.Equal(copies, Copies(command));
        return (command, copies - 1);
    }

    private int Copies(Published command) => _gateway.All().Count(published => published.CommandId == command.CommandId);

    /// <summary>The code of the refusal the app was told, which says that nothing changed.</summary>
    private static async Task<string> RefusedWith(Task request) => CodeOf(await Record.ExceptionAsync(() => request.WaitAsync(s_patience)));

    /// <summary>The code of the refusal beside the unknown outcome the app was told.</summary>
    private static async Task<string> UnknownAfter(Task request, Published command)
    {
        OutcomeUnknownException unknown = await Assert.ThrowsAsync<OutcomeUnknownException>(() => request.WaitAsync(s_patience));
        Assert.Equal(command.CommandId, unknown.CommandId);
        return CodeOf(unknown.InnerException);
    }

    private static string CodeOf(Exception? refusal) => refusal switch
    {
        RejectedException rejected => rejected.Code,
        RoomException failed => failed.Code,
        _ => $"no refusal: {refusal}",
    };

    private static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + s_patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(10);
        }
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task C44_A_command_that_was_sent_once_and_is_refused_changed_nothing(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        await Refuse(client, await _gateway.Next("cmd/add"), code);
        Assert.Equal(code, await RefusedWith(adding));
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task C44_A_command_succeeds_when_one_copy_is_refused_and_the_other_runs(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");

        // The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
        (Published command, _) = await RefuseOneCopy(client, code);
        Assert.False(adding.IsCompleted);

        // The app hears at once of a room that is gone, and the command still gets its own reply.
        Assert.Equal(code is "room-not-found" or "stale-room" or "not-member", room.IsClosed);
        await _gateway.Reply(client.ClientId, command.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task C44_A_command_of_which_every_copy_is_refused_changed_nothing(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, int left) = await RefuseOneCopy(client, "handler-error");
        Assert.False(adding.IsCompleted);
        for (int copy = 0; copy < left; copy++)
        {
            await Refuse(client, command, code);
        }

        Assert.Equal(code, await RefusedWith(adding));
    }

    [Theory]
    [InlineData("not-member")]
    [InlineData("nope")]
    public async Task C44_A_command_has_an_unknown_outcome_when_one_copy_is_refused_and_the_other_gets_no_reply(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon, requestTimeout: TimeSpan.FromSeconds(3));
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, _) = await RefuseOneCopy(client, code);
        Assert.False(adding.IsCompleted);
        Assert.Equal(code, await UnknownAfter(adding, command));
    }

    [Theory]
    [InlineData("not-member")]
    [InlineData("nope")]
    public async Task C44_A_command_has_an_unknown_outcome_soon_when_only_a_copy_of_the_connection_before_has_no_reply(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        await _gateway.Next("cmd/add");
        await Reconnect(client);
        Published second = await _gateway.Next("cmd/add");
        long refusedAt = Environment.TickCount64;
        await Refuse(client, second, code);
        Assert.Equal(code, await UnknownAfter(adding, second));

        // The gateway can pass on a reply to the first copy.
        Assert.InRange(Environment.TickCount64 - refusedAt, 2900, long.MaxValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task C44_A_reply_that_the_gateway_passes_on_from_the_connection_before_is_not_taken_for_the_last_one(bool runs)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        Published first = await _gateway.Next("cmd/add");
        await Reconnect(client);
        Published second = await _gateway.Next("cmd/add");
        await Refuse(client, first, "not-committed");
        await Task.Delay(5 * s_soon);
        Assert.False(adding.IsCompleted);
        if (runs)
        {
            await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
            Assert.Equal(5, await adding.WaitAsync(s_patience));
        }
        else
        {
            await Refuse(client, second, "nope");
            Assert.Equal("nope", await RefusedWith(adding));
        }
    }

    [Fact]
    public async Task C44_A_reply_passed_on_before_the_command_is_sent_again_does_not_count_for_the_copies_after_it()
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        int copies = Copies(first);
        for (int copy = 0; copy < 5; copy++)
        {
            await Refuse(client, first, "unavailable");
        }

        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(() => Copies(first) >= copies + 2, "two copies on the new connection");
        await Refuse(client, first, "not-committed");

        // One of the copies on this connection has no reply yet.
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(adding.IsCompleted);
        await _gateway.Reply(client.ClientId, first.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Theory]
    [InlineData("not-joined", true)]
    [InlineData("rate-limited", true)]
    [InlineData("rate-limited", false)]
    public async Task C44_A_command_has_the_same_outcome_whichever_of_a_refusal_and_a_limit_comes_first(string limit, bool refusalIsFirst)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon, requestTimeout: TimeSpan.FromMinutes(1));
        Task<int> adding = room.RequestAsync<int>("add");
        Published command = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        int answered = Copies(command);
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(() => Copies(command) >= answered + 2, "two copies on the new connection");
        if (!refusalIsFirst)
        {
            await Refuse(client, command, limit);
            answered++;
        }

        // The client sends no more once it has read this. It may send one copy before.
        await Refuse(client, command, "not-committed");
        answered++;
        int copies = Copies(command);
        DateTime deadline = DateTime.UtcNow + s_patience;
        while (!adding.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (answered < Copies(command))
            {
                await Refuse(client, command, refusalIsFirst ? limit : "not-committed");
                answered++;
            }
            else
            {
                await Task.Delay(10);
            }
        }

        Assert.Equal("not-committed", await UnknownAfter(adding, command));
        Assert.InRange(Copies(command), copies, copies + 1);
    }

    [Fact]
    public async Task A_command_is_sent_again_on_the_next_connection_after_one_of_its_copies_was_refused()
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, int left) = await RefuseOneCopy(client, "not-committed");
        await Reconnect(client);
        await Until(() => Copies(command) == left + 2, "the copy of the new connection");
        await _gateway.Reply(client.ClientId, command.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_command_is_sent_again_when_one_copy_is_refused_and_the_room_cannot_be_reached_for_the_other()
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, int left) = await RefuseOneCopy(client, "not-committed");
        for (int copy = 0; copy < left; copy++)
        {
            await Refuse(client, command, "unavailable");
        }

        await Until(() => Copies(command) == left + 2, "another copy");
        await Refuse(client, command, "nope");

        // The copy for which the room could not be reached may have run.
        Assert.Equal("nope", await UnknownAfter(adding, command));
    }

    [Theory]
    [InlineData("not-joined")]
    [InlineData("rate-limited")]
    [InlineData("too-many-requests")]
    public async Task C44_A_command_changed_nothing_when_one_copy_is_refused_and_the_gateway_did_nothing_with_the_other(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, int left) = await RefuseOneCopy(client, "not-committed");
        for (int copy = 0; copy < left; copy++)
        {
            await Refuse(client, command, code);
        }

        Assert.Equal("not-committed", await RefusedWith(adding));
        Assert.False(room.IsClosed);
    }

    [Fact]
    public async Task A_command_of_a_room_that_closed_while_the_client_was_away_has_an_unknown_outcome()
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        await Refuse(client, await _gateway.Next("sys/join"), "room-not-found");
        Published second = await _gateway.Next("cmd/add");
        await Refuse(client, second, "not-joined");
        Assert.Equal("not-joined", await UnknownAfter(adding, second));
        Assert.Equal(RoomClosedReason.Lost, room.ClosedReason);
    }

    [Fact]
    public async Task A_copy_the_gateway_did_nothing_with_leaves_no_doubt()
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        await Refuse(client, await _gateway.Next("cmd/add"), "not-joined");
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Refuse(client, await _gateway.Next("cmd/add"), "not-member");
        Assert.Equal("not-member", await RefusedWith(adding));
    }

    [Fact]
    public async Task A_command_of_which_a_copy_was_refused_has_an_unknown_outcome_when_the_client_is_disposed()
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<int> adding = room.RequestAsync<int>("add");
        (Published command, _) = await RefuseOneCopy(client, "nope");
        await client.DisposeAsync();
        Assert.Equal("nope", await UnknownAfter(adding, command));
    }

    [Fact]
    public async Task A_page_of_history_that_is_refused_says_why_however_often_it_was_asked_for()
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon);
        Task<HistoryPage> reading = room.GetHistoryAsync();
        await _gateway.Next("sys/history");
        await Refuse(client, await _gateway.Next("sys/history"), "not-member");
        Assert.Equal("not-member", await RefusedWith(reading));
        Assert.Equal(RoomClosedReason.Removed, room.ClosedReason);
    }

    // ---------------------------------------------------------------- a room that was created again

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task C45_A_stale_command_does_not_end_the_room_that_was_created_in_place_of_its_own(bool mayHaveRun, bool snapshotIsLost)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        ConcurrentQueue<string> seen = new();
        room.OnSnapshot((view, _) => seen.Enqueue("S" + view!.Value));
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}"));
        Task<int> adding = room.RequestAsync<int>("add");
        Published first = await _gateway.Next("cmd/add");
        await (mayHaveRun ? _gateway.Disconnect(client.ClientId) : Refuse(client, first, "not-joined"));
        Published rejoin = await _gateway.Next("sys/join");
        if (!snapshotIsLost)
        {
            await SendNewSnapshot();
        }

        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined", se: "e1", at: 0, ri: "i2");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal("i1", second.Body.GetProperty("ri").GetString());
        await Refuse(client, second, "stale-room");
        Task<int> stale = adding;
        if (!mayHaveRun)
        {
            Assert.Equal("stale-room", await RefusedWith(stale));
        }

        Assert.False(room.IsClosed);

        if (snapshotIsLost)
        {
            // A command the app makes now is meant for what it sees, the old room. It changes nothing and ends nothing.
            adding = room.RequestAsync<int>("add");
            Published third = await _gateway.Next("cmd/add");
            Assert.Equal("i1", third.Body.GetProperty("ri").GetString());
            await Refuse(client, third, "stale-room");
            Assert.Equal("stale-room", await RefusedWith(adding));
            Assert.False(room.IsClosed);

            // The room asks for the snapshot, long before its next idle check, and again when that one is lost too.
            Published firstSync = await _gateway.Next("sys/sync");
            await _gateway.Reply(client.ClientId, firstSync.CommandId, code: "resynced", se: "e1", at: 0, ri: "i2");
            Published secondSync = await _gateway.Next("sys/sync");
            await SendNewSnapshot();
            await _gateway.Reply(client.ClientId, secondSync.CommandId, code: "resynced", se: "e1", at: 0, ri: "i2");
        }

        await _gateway.Event(client.ClientId, seq: 1, value: 101, ri: "i2");
        await Until(() => seen.Count == 3, "the new room's event");
        Assert.Equal(["S0", "S100", "E101#1"], seen);

        // The new room takes commands, and one that finds it gone ends it.
        adding = room.RequestAsync<int>("add");
        Published command = await _gateway.Next("cmd/add");
        Assert.Equal("i2", command.Body.GetProperty("ri").GetString());
        await _gateway.Reply(client.ClientId, command.CommandId, d: "102", ri: "i2");
        Assert.Equal(102, await adding.WaitAsync(s_patience));
        adding = room.RequestAsync<int>("add");
        await Refuse(client, await _gateway.Next("cmd/add"), "stale-room");
        Assert.Equal("stale-room", await RefusedWith(adding));
        Assert.Equal(RoomClosedReason.Lost, room.ClosedReason);
        if (mayHaveRun)
        {
            Assert.Equal("stale-room", await UnknownAfter(stale, second));
        }

        Task SendNewSnapshot() => _gateway.Snapshot(client.ClientId, at: 0, value: 100, ri: "i2");
    }

    [Fact]
    public async Task C45_A_sync_whose_snapshot_is_lost_tells_that_the_room_was_created_again()
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced", se: "e1", at: 0, ri: "i2");
        await syncing.WaitAsync(s_patience);
        Task<int> adding = room.RequestAsync<int>("add");
        await Refuse(client, await _gateway.Next("cmd/add"), "stale-room");
        Assert.Equal("stale-room", await RefusedWith(adding));
        Assert.False(room.IsClosed);

        // It asks for the snapshot long before its next idle check.
        Published again = await _gateway.Next("sys/sync");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 100, ri: "i2");
        await _gateway.Reply(client.ClientId, again.CommandId, code: "resynced", se: "e1", at: 0, ri: "i2");
        await Until(() => room.View == new Counter(100), "the state of the new room");
    }

    // ---------------------------------------------------------------- a limit of the gateway

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task C46_A_command_that_may_have_run_is_sent_again_after_a_limit_was_hit(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join(retryInterval: s_soon, requestTimeout: TimeSpan.FromSeconds(3));
        Task<int> adding = room.RequestAsync<int>("add");
        await _gateway.Next("cmd/add");
        Published second = await _gateway.Next("cmd/add");
        await Refuse(client, second, code);
        int copies = Copies(second);
        await Until(() => Copies(second) > copies, "another copy");
        Assert.False(adding.IsCompleted);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));

        // While the limit lasts, its time runs out like that of any other.
        Task<int> limited = room.RequestAsync<int>("limited");
        await _gateway.Next("cmd/limited");
        for (int copy = 0; copy < 3; copy++)
        {
            await Refuse(client, await _gateway.Next("cmd/limited"), code);
        }

        OutcomeUnknownException unknown = await Assert.ThrowsAsync<OutcomeUnknownException>(() => limited.WaitAsync(s_patience));
        Assert.Null(unknown.InnerException);
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task C46_A_command_that_was_sent_once_fails_at_once_when_a_limit_was_hit(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        Task<int> adding = room.RequestAsync<int>("add");
        await Refuse(client, await _gateway.Next("cmd/add"), code);
        Assert.Equal(code, await RefusedWith(adding));
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task C46_A_join_that_may_have_been_accepted_is_sent_again_after_a_limit_was_hit(string code)
    {
        GrainWireClient client = await Connect(retryInterval: s_soon);
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        await _gateway.Next("sys/join");
        Published second = await _gateway.Next("sys/join");
        await Refuse(client, second, code);
        int copies = Copies(second);
        await Until(() => Copies(second) > copies, "another copy");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 7);
        await _gateway.Reply(client.ClientId, second.CommandId, code: "joined");
        Assert.Equal(new Counter(7), (await joining.WaitAsync(s_patience)).View);
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task C46_A_room_is_joined_again_later_when_its_rejoin_hits_a_limit(string code)
    {
        (GrainWireClient client, Room<Counter> room) = await Join();
        await _gateway.Disconnect(client.ClientId);
        Published limited = await _gateway.Next("sys/join");
        await Refuse(client, limited, code);
        Published rejoin = await _gateway.Next("sys/join");
        Assert.NotEqual(limited.CommandId, rejoin.CommandId);
        Assert.False(room.IsClosed);
        await _gateway.Snapshot(client.ClientId, at: 3, value: 3);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(() => room.View == new Counter(3), "the room's state");
    }
}
