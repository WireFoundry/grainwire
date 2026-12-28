using System.Text;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// What a room hands to the processes that listen to its events for server code, and when: only what an operation
/// committed, after its save, and without a trace in what members get.
/// </summary>
[Collection(ClusterCollection.Name)]
public class RoomEventSendingTests(ClusterFixture fixture)
{
    private const string Topic = "task-1";
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private readonly FakeGateway _gateway = new(fixture.Cluster.Client);

    private IScriptedRoom Grain(RoomAddress room) => fixture.Cluster.Client.GetGrain<IScriptedRoom>(room.ToGrainId());

    /// <summary>A room with alice in it and one process, "p1", that listens to <see cref="Topic"/> as number 1.</summary>
    private async Task<(RoomAddress Room, RoomScript Script, RecordingListener Listener)> ListenedRoom(string type = "scripted")
    {
        RoomAddress room = Rooms.New(type);
        Assert.Equal(ReplyStatus.Ok, (await _gateway.Join(room, "alice", "a1")).Status);
        return (room, RoomScript.For(room.Id), await Listen(room, "p1", 1, Topic));
    }

    private async Task<RecordingListener> Listen(RoomAddress room, string process, long number, string topic)
    {
        RecordingListener listener = RoomScript.For(room.Id).Listeners.GetOrAdd(process, _ => new RecordingListener());
        Assert.Null(await Grain(room).ListenHere(process, number, topic));
        return listener;
    }

    /// <summary>Lets the room run <paramref name="code"/> as the handler of a command from alice.</summary>
    private Task<RoomReply> Run(RoomAddress room, Action<ScriptedRoom> code, string? commandId = null, string clientId = "a1") =>
        Run(room, r =>
        {
            code(r);
            return Task.FromResult<object?>(null);
        }, commandId, clientId);

    private Task<RoomReply> Run(RoomAddress room, Func<ScriptedRoom, Task<object?>> code, string? commandId = null, string clientId = "a1")
    {
        RoomScript.For(room.Id).Run = code;
        return _gateway.Command(room, "alice", clientId, "run", commandId: commandId);
    }

    private async Task<int> Changes(RoomAddress room, string clientId = "a1") =>
        FakeGateway.Read<int>((await _gateway.Command(room, "alice", clientId, "changes")).Data);

    private static string? Failure(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    // ---------------------------------------------------------------- what a committed operation sends

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    [InlineData("scripted-none")]
    [InlineData("pscripted-none")]
    public async Task A_committed_command_sends_its_events_as_one_batch_in_order_to_those_who_listen_to_their_topic(string type)
    {
        (RoomAddress room, _, RecordingListener one) = await ListenedRoom(type);
        await Listen(room, "p1", 2, "task-2");
        await Listen(room, "p1", 3, Topic);
        RecordingListener two = await Listen(room, "p2", 1, "task-2");
        RecordingListener other = await Listen(room, "p3", 1, "task-3");

        RoomReply reply = await Run(room, r =>
        {
            r.State.Changes++;
            r.ToServer(Topic, "first", new { r.State.Changes });
            r.ToServer("task-2", "second");
            r.ToServer("task-4", "for-nobody");
            r.ToServer(Topic, "third", new { Text = "é" });
        });

        Assert.Equal(ReplyStatus.Ok, reply.Status);
        RoomEventBatch batch = Assert.Single(one.Batches);
        Assert.Equal((room, reply.Incarnation, null), (batch.Room, batch.Incarnation, batch.End));
        Assert.Equal(["first", "second", "third"], batch.Items.Select(item => item.Name));
        Assert.Equal([1, 3], batch.Items[0].Numbers.Order());
        Assert.Equal([2], batch.Items[1].Numbers);
        Assert.Equal([1, 3], batch.Items[2].Numbers.Order());
        Assert.Equal(1, JsonDocument.Parse(batch.Items[0].Data!).RootElement.GetProperty("changes").GetInt32());
        Assert.Null(batch.Items[1].Data);
        Assert.Equal("é", JsonDocument.Parse(batch.Items[2].Data!).RootElement.GetProperty("text").GetString());
        Assert.Equal(["second"], two.Events);
        Assert.Empty(other.Batches);
    }

    [Fact]
    public async Task Work_that_a_room_runs_itself_sends_like_a_command_and_each_operation_has_a_batch_of_its_own()
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom();
        script.Run = r =>
        {
            r.State.Changes++;
            r.ToServer(Topic, "changed", r.State.Changes);
            return Task.FromResult<object?>(null);
        };

        Assert.Null(await Grain(room).Execute(times: 2));

        Assert.Equal(2, listener.Batches.Count);
        Assert.Equal(["changed:1", "changed:2"], listener.Events);
    }

    [Fact]
    public async Task What_a_hook_sends_goes_out_with_the_command_it_ran_in()
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom();
        await _gateway.Detach(room, "a1");
        script.Presence = (r, player, status) =>
        {
            r.ToServer(Topic, $"{player.Value}-{status}");
            return Task.CompletedTask;
        };

        // The command attaches alice's new connection, so the room runs OnPresenceChanged in the same operation.
        await Run(room, r => r.ToServer(Topic, "command"), clientId: "a2");

        Assert.Equal(["command", "alice-Online"], Assert.Single(listener.Batches).Items.Select(item => item.Name));
    }

    [Fact]
    public async Task Events_leave_only_after_the_save()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom("pscripted");
        SharedTestStorage.HeldWrite write = new();
        SharedTestStorage.HoldRecordWrites[room.Id] = write;
        try
        {
            Task<RoomReply> reply = Run(room, r => r.ToServer(Topic, "changed"));
            await write.Begun.Task.WaitAsync(s_limit);
            Assert.Empty(listener.Batches);

            write.Released.SetResult();
            Assert.Equal(ReplyStatus.Ok, (await reply.WaitAsync(s_limit)).Status);
            Assert.Equal(["changed"], listener.Events);
        }
        finally
        {
            write.Released.TrySetResult();
            SharedTestStorage.HoldRecordWrites.TryRemove(room.Id, out _);
        }
    }

    [Fact]
    public async Task Work_a_handler_left_running_cannot_send_to_the_server_while_the_room_is_saving()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom("pscripted");
        SharedTestStorage.HeldWrite write = new();
        SharedTestStorage.HoldRecordWrites[room.Id] = write;
        Task<string?>? late = null;
        try
        {
            Task<RoomReply> reply = Run(room, r =>
            {
                r.ToServer(Topic, "in-time");
                late = SendLate(r);
            });
            await write.Begun.Task.WaitAsync(s_limit);
            Assert.Equal(nameof(InvalidOperationException), await late!.WaitAsync(s_limit));

            write.Released.SetResult();
            Assert.Equal(ReplyStatus.Ok, (await reply.WaitAsync(s_limit)).Status);
            Assert.Equal(["in-time"], listener.Events);
        }
        finally
        {
            write.Released.TrySetResult();
            SharedTestStorage.HoldRecordWrites.TryRemove(room.Id, out _);
        }

        async Task<string?> SendLate(ScriptedRoom r)
        {
            // Goes on in the room, as the room's own scheduler runs it, once the save has begun.
            await write.Begun.Task;
            return Failure(() => r.ToServer(Topic, "too-late"));
        }
    }

    [Fact]
    public async Task Work_that_one_operation_left_running_cannot_send_with_the_next_one()
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom("pscripted");
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>? late = null;
        script.Run = async r =>
        {
            if (late is null)
            {
                r.ToServer(Topic, "first");
                late = SendAfter(gate.Task, r, "late");
            }
            else
            {
                // The late work goes on inside this operation, before and after which the operation sends itself.
                r.ToServer(Topic, "second");
                gate.SetResult();
                await late;
                r.ToServer(Topic, "third");
            }

            return null;
        };

        Assert.Null(await Grain(room).Execute(times: 2).WaitAsync(s_limit));

        Assert.Equal(nameof(InvalidOperationException), await late!);
        Assert.Equal(["first"], listener.Batches[0].Items.Select(item => item.Name));
        Assert.Equal(["second", "third"], listener.Batches[1].Items.Select(item => item.Name));
        Assert.Equal(2, listener.Batches.Count);
    }

    [Fact]
    public async Task Work_that_a_handler_left_running_cannot_send_with_a_hook_of_the_same_operation()
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom();
        await _gateway.Detach(room, "a1");
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>? late = null;
        script.Presence = async (r, _, _) =>
        {
            gate.SetResult();
            await late!;
            r.ToServer(Topic, "hook");
        };

        RoomReply reply = await Run(room, r =>
        {
            r.ToServer(Topic, "command");
            late = SendAfter(gate.Task, r, "late");
        }, clientId: "a2").WaitAsync(s_limit);

        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Equal(nameof(InvalidOperationException), await late!);
        Assert.Equal(["command", "hook"], listener.Events);
    }

    private static async Task<string?> SendAfter(Task gate, ScriptedRoom room, string name)
    {
        await gate;
        return Failure(() => room.ToServer(Topic, name));
    }

    [Fact]
    public async Task A_handler_can_send_after_everything_it_awaits()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom();
        RoomAddress other = Rooms.New("scripted");
        await _gateway.Join(other, "alice", "a1");
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource outside = new();

        Task<RoomReply> reply = Run(room, async r =>
        {
            await Task.Yield();
            r.ToServer(Topic, "after-yield");
            await Task.Delay(1);
            r.ToServer(Topic, "after-delay");

            // Another room's operation, which sends too, and has nobody who listens.
            RoomScript.For(other.Id).Run = o =>
            {
                o.ToServer(Topic, "other-room");
                return Task.FromResult<object?>(null);
            };
            await Grain(other).Execute(times: 1);
            r.ToServer(Topic, "after-a-call");
            await r.Nested(async () =>
            {
                await Task.Yield();
                r.ToServer(Topic, "nested");
            });
            await Task.WhenAll(SendAfter(Task.Delay(1), r, "awaited-work"));
            waiting.SetResult();
            await outside.Task;
            r.ToServer(Topic, "after-the-test");
            return null;
        });
        await waiting.Task.WaitAsync(s_limit);
        outside.SetResult();

        Assert.Equal(ReplyStatus.Ok, (await reply.WaitAsync(s_limit)).Status);
        Assert.Equal(
            ["after-yield", "after-delay", "after-a-call", "nested", "awaited-work", "after-the-test"],
            Assert.Single(listener.Batches).Items.Select(item => item.Name));
    }

    [Fact]
    public async Task A_process_gets_the_events_through_a_reference_and_its_subscription_gives_them_to_the_app()
    {
        RoomAddress room = Rooms.New("scripted");
        string incarnation = (await _gateway.Join(room, "alice", "a1")).Incarnation!;
        RoomEventReaders readers = new(new JsonRoomSerializer());
        ReadersObserver observer = new(readers);
        RoomEventProcess process = new() { Id = "p1", Observer = fixture.Cluster.Client.CreateObjectReference<IRoomEventObserver>(observer) };
        (long number, RoomEventSubscription subscription) = readers.Add(room, incarnation, Topic, askedAt: 0);
        await fixture.Cluster.Client.GetGrain<IRoomEventGrain>(room.ToGrainId()).SubscribeEvents(new RoomEventSubscribeRequest { Process = process, Incarnation = incarnation, Topic = Topic, Number = number });
        Assert.True(readers.Confirm(subscription, number));

        await Run(room, r =>
        {
            r.ToServer(Topic, "changed", 1);
            r.ToServer(Topic, "changed", 2);
        });

        using CancellationTokenSource limit = new(s_limit);
        List<RoomServerEvent> read = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
        {
            read.Add(change);
            if (read.Count == 2)
            {
                break;
            }
        }

        Assert.All(read, change => Assert.Equal((room, incarnation, Topic, "changed"), (change.Room, change.Incarnation, change.Topic, change.Name)));
        Assert.Equal([1, 2], read.Select(change => change.Data.As<int>()));
        GC.KeepAlive(observer);
    }

    private sealed class ReadersObserver(RoomEventReaders readers) : IRoomEventObserver
    {
        public Task Deliver(RoomEventBatch batch)
        {
            readers.Deliver(batch);
            return Task.CompletedTask;
        }
    }

    // ---------------------------------------------------------------- what sends nothing

    public static TheoryData<string, string> FailuresByRoom()
    {
        TheoryData<string, string> data = [];
        foreach (string type in (string[])["scripted", "pscripted", "scripted-none", "pscripted-none"])
        {
            foreach (string failure in (string[])["reject", "throw", "event-cannot-be-written", "result-cannot-be-written"])
            {
                data.Add(type, failure);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FailuresByRoom))]
    public async Task A_command_that_fails_sends_nothing_to_the_server(string type, string failure)
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom(type);

        RoomReply reply = await Run(room, r =>
        {
            r.ToServer(Topic, "before");
            switch (failure)
            {
                case "reject":
                    r.Refuse();
                    break;
                case "throw":
                    throw new InvalidOperationException("boom");
                case "event-cannot-be-written":
                    r.ToServer(Topic, "unwritable", new Unwritable());
                    break;
            }

            return Task.FromResult<object?>(new Unwritable());
        });

        Assert.Equal(failure == "reject" ? ReplyStatus.Rejected : ReplyStatus.Error, reply.Status);
        Assert.Empty(listener.Batches);

        // The process still listens, and gets nothing of the failed command later either.
        await Run(room, r => r.ToServer(Topic, "after"));
        Assert.Equal(["after"], listener.Events);
    }

    [Theory]
    [InlineData("scripted", "reject")]
    [InlineData("scripted", "throw")]
    [InlineData("scripted", "result-cannot-be-written")]
    [InlineData("pscripted", "reject")]
    [InlineData("pscripted", "throw")]
    [InlineData("pscripted", "result-cannot-be-written")]
    [InlineData("scripted-none", "reject")]
    [InlineData("pscripted-none", "reject")]
    public async Task A_command_that_fails_while_it_attaches_its_sender_sends_nothing_of_the_presence_hook_either(string type, string failure)
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom(type);
        await _gateway.Join(room, "bob", "b1");
        await _gateway.Detach(room, "a1");
        script.Presence = (r, player, status) =>
        {
            r.State.Changes++;
            r.ToAll("hook", $"{player.Value}-{status}");
            r.ToServer(Topic, $"{player.Value}-{status}");
            return Task.CompletedTask;
        };

        RoomReply reply = await Run(room, r =>
        {
            r.ToServer(Topic, "command");
            switch (failure)
            {
                case "reject":
                    r.Refuse();
                    break;
                case "throw":
                    throw new InvalidOperationException("boom");
            }

            return Task.FromResult<object?>(new Unwritable());
        }, clientId: "a2");

        Assert.Equal(failure == "reject" ? ReplyStatus.Rejected : ReplyStatus.Error, reply.Status);
        Assert.Empty(listener.Batches);

        // Members learn of the presence as before, and what the hook changed is kept.
        await _gateway.WaitFor("b1", events => events.Any(e => e.Type == "hook" && e.Json == "\"alice-Online\""));
        Assert.Equal(1, await Changes(room, "a2"));
        await Run(room, r => r.ToServer(Topic, "after"), clientId: "a2");
        Assert.Equal(["after"], listener.Events);
    }

    [Fact]
    public async Task A_payload_that_cannot_be_written_fails_the_command_also_when_nobody_listens()
    {
        RoomAddress room = Rooms.New("scripted");
        await _gateway.Join(room, "alice", "a1");

        RoomReply reply = await Run(room, r =>
        {
            r.State.Changes++;
            r.ToServer(Topic, "unwritable", new Unwritable());
        });

        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (reply.Status, reply.Code));
        Assert.Equal(0, await Changes(room));
    }

    private sealed class Unwritable
    {
        public int Value => throw new InvalidOperationException("This cannot be written.");
    }

    [Theory]
    [InlineData("pscripted")]
    [InlineData("pscripted-none")]
    public async Task A_failed_save_sends_nothing_to_the_server(string type)
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom(type);
        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            RoomReply reply = await Run(room, r =>
            {
                r.State.Changes++;
                r.ToServer(Topic, "changed", r.State.Changes);
            });
            Assert.Equal(Wire.Codes.NotCommitted, reply.Code);
            Assert.Equal(nameof(RoomNotCommittedException), await Grain(room).Execute(times: 1));
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.Empty(listener.Batches);
        Assert.Null(await Grain(room).Execute(times: 1));
        Assert.Equal(["changed:1"], listener.Events);
    }

    [Fact]
    public async Task A_repeated_command_sends_once_and_one_that_failed_before_sends_when_it_succeeds()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom("pscripted");

        await Run(room, r =>
        {
            r.ToServer(Topic, "refused");
            r.Refuse();
        }, commandId: "c1");
        RoomReply first = await Run(room, r => r.ToServer(Topic, "changed"), commandId: "c1");
        RoomReply second = await Run(room, r => r.ToServer(Topic, "again"), commandId: "c1");

        Assert.Equal((ReplyStatus.Ok, ReplyStatus.Ok), (first.Status, second.Status));
        Assert.Equal(["changed"], listener.Events);
    }

    [Fact]
    public async Task A_save_that_worked_but_was_reported_as_failed_sends_nothing_and_neither_does_the_retry()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom("pscripted");
        static void Change(ScriptedRoom r)
        {
            r.State.Changes++;
            r.ToServer(Topic, "changed", r.State.Changes);
        }

        SharedTestStorage.FailAfterRecordWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await Run(room, Change, commandId: "c1")).Code);
        }
        finally
        {
            SharedTestStorage.FailAfterRecordWrites.TryRemove(room.Id, out _);
        }

        // The loss that the design names: the change is there, and the server hears of it only by reading the room.
        Assert.Equal(ReplyStatus.Ok, (await Run(room, Change, commandId: "c1")).Status);
        Assert.Equal(1, await Changes(room));
        Assert.Empty(listener.Batches);
    }

    // ---------------------------------------------------------------- limits

    [Theory]
    [InlineData(64, 0, null)]
    [InlineData(65, 0, nameof(InvalidOperationException))]
    [InlineData(1, 256 * 1024, null)]
    [InlineData(1, (256 * 1024) + 1, nameof(InvalidOperationException))]
    [InlineData(4, 64 * 1024, null)]
    [InlineData(5, 64 * 1024, nameof(InvalidOperationException))]
    public async Task One_operation_sends_64_events_with_256_KiB_together_and_no_more(int count, int bytes, string? expected)
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom();
        void SendAll(ScriptedRoom r)
        {
            for (int i = 0; i < count; i++)
            {
                r.ToServer(Topic, $"n{i}", Payload(bytes));
            }
        }

        // Caught by the handler: what fitted is sent.
        string? failure = null;
        Assert.Equal(ReplyStatus.Ok, (await Run(room, r => failure = Failure(() => SendAll(r)))).Status);
        Assert.Equal(expected, failure);
        List<RoomEventItem> sent = [.. listener.Batches.SelectMany(batch => batch.Items)];
        int batches = listener.Batches.Count;
        Assert.Equal(expected is null ? count : count - 1, sent.Count);
        Assert.All(sent, item => Assert.Equal(bytes, item.Data?.Length ?? 0));

        // Let through: the command fails and sends nothing. The operation before does not count.
        RoomReply reply = await Run(room, SendAll);
        Assert.Equal(expected is null ? ReplyStatus.Ok : ReplyStatus.Error, reply.Status);
        Assert.Equal(expected is null ? batches + 1 : batches, listener.Batches.Count);
    }

    [Fact]
    public async Task An_event_that_is_too_large_leaves_room_for_a_smaller_one()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom();
        List<string?> failures = [];

        await Run(room, r =>
        {
            failures.Add(Failure(() => r.ToServer(Topic, "first", Payload(200 * 1024))));
            failures.Add(Failure(() => r.ToServer(Topic, "second", Payload(100 * 1024))));
            failures.Add(Failure(() => r.ToServer(Topic, "third", Payload(56 * 1024))));
            failures.Add(Failure(() => r.ToServer(Topic, "fourth", Payload(2))));
            failures.Add(Failure(() => r.ToServer(Topic, "fifth")));
        });

        Assert.Equal([null, nameof(InvalidOperationException), null, nameof(InvalidOperationException), null], failures);
        Assert.Equal(["first", "third", "fifth"], Assert.Single(listener.Batches).Items.Select(item => item.Name));
    }

    // In a stored room with RollbackMode.None there is no copy to go back to, so any failed hook makes the room read its
    // record again. That takes the command's own change with it, and the command must not look committed.
    [Theory]
    [InlineData("scripted", true)]
    [InlineData("pscripted", true)]
    [InlineData("scripted-none", true)]
    [InlineData("pscripted-none", false)]
    public async Task Nested_work_and_hooks_count_with_the_command_and_a_hook_past_the_limit_fails_alone_if_it_can_be_undone(
        string type, bool commits)
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom(type);
        await _gateway.Detach(room, "a1");
        string? hook = null;
        script.Presence = (r, _, _) =>
        {
            r.ToServer(Topic, "hook-fits");
            hook = Failure(() => r.ToServer(Topic, "hook-too-many"));
            r.ToServer(Topic, "hook-fails");
            return Task.CompletedTask;
        };

        RoomReply reply = await Run(room, async r =>
        {
            r.State.Changes++;
            SendMany(r, 40);
            await r.Nested(() =>
            {
                SendMany(r, 23);
                return Task.CompletedTask;
            });
            return null;
        }, clientId: "a2");

        // The hook let the second exception through, so it fails like any hook, and what it sent is dropped.
        Assert.Equal(nameof(InvalidOperationException), hook);
        Assert.Equal(commits ? (ReplyStatus.Ok, null) : (ReplyStatus.Error, Wire.Codes.NotCommitted), (reply.Status, reply.Code));
        Assert.Equal(commits ? Enumerable.Repeat("many", 63) : [], listener.Events);
        Assert.Equal(commits ? 1 : 0, await Changes(room, "a2"));
    }

    [Fact]
    public async Task What_a_failed_hook_sent_does_not_count_for_the_next_one_and_what_a_hook_that_worked_sent_does()
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom();
        await _gateway.Join(room, "bob", "b1");
        await _gateway.Join(room, "carol", "c1");
        List<string?> failures = [];
        script.Presence = (r, player, _) =>
        {
            switch (player.Value)
            {
                case "alice":
                    SendMany(r, 64);
                    throw new InvalidOperationException("boom");
                case "bob":
                    SendMany(r, 60);
                    break;
                default:
                    failures.Add(Failure(() => SendMany(r, 4)));
                    failures.Add(Failure(() => SendMany(r, 1)));
                    break;
            }

            return Task.CompletedTask;
        };

        // One operation, in which the hook runs for each of the three.
        await _gateway.Room(room).Detach(new DetachRequest
        {
            Gateway = _gateway.Ref.Id,
            Connections = [new ConnectionId("a1", 1), new ConnectionId("b1", 1), new ConnectionId("c1", 1)],
        });

        Assert.Equal([null, nameof(InvalidOperationException)], failures);
        Assert.Equal(64, Assert.Single(listener.Batches).Items.Count);
    }

    private static void SendMany(ScriptedRoom room, int count)
    {
        for (int i = 0; i < count; i++)
        {
            room.ToServer(Topic, "many");
        }
    }

    /// <summary>A payload whose JSON has exactly this many bytes, or none for 0.</summary>
    private static string? Payload(int bytes) => bytes == 0 ? null : new string('x', bytes - 2);

    // ---------------------------------------------------------------- the end of a room

    [Theory]
    [InlineData("scripted", RoomEventsEnd.RoomClosed)]
    [InlineData("pscripted", RoomEventsEnd.Interrupted)]
    public async Task A_room_that_is_deactivated_tells_those_who_listen_before_they_ask(string type, RoomEventsEnd end)
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom(type);

        await Grain(room).Deactivate();

        // This listener renews nothing, so nothing but the notice can tell it.
        await Polling.Until(() => listener.Batches.Count > 0, "the notice");
        RoomEventBatch notice = Assert.Single(listener.Batches);
        Assert.Equal((room, end), (notice.Room, notice.End));
        Assert.Equal([1], notice.Ended);
    }

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task Events_of_the_operation_that_closes_the_room_are_dropped_and_do_not_make_it_fail(string type)
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom(type);

        RoomReply reply = await Run(room, r =>
        {
            r.ToServer(Topic, "before");
            r.Close();
            r.ToServer(Topic, "after");
        });

        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Empty(listener.Events);
        Assert.Equal(RoomEventsEnd.RoomClosed, Assert.Single(listener.Batches).End);
        await _gateway.WaitFor("a1", events => events.Any(e => e.Type == Wire.Types.Closed));
        Assert.Equal(Wire.Codes.RoomNotFound, (await _gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task Work_that_goes_on_after_the_room_closed_reaches_nobody_who_listened_to_it(string type)
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom(type);
        int runs = 0;
        script.Run = r =>
        {
            r.ToServer(Topic, $"run-{++runs}");
            if (runs == 2)
            {
                r.Close();
            }

            return Task.FromResult<object?>(null);
        };

        Assert.Null(await Grain(room).Execute(times: 3));

        Assert.Equal(3, runs);
        Assert.Equal(["run-1"], listener.Events);
    }

    [Theory]
    [InlineData("scripted", false)]
    [InlineData("pscripted", true)]
    public async Task The_last_members_departure_sends_unless_an_in_memory_room_ends_with_it(string type, bool sends)
    {
        (RoomAddress room, RoomScript script, RecordingListener listener) = await ListenedRoom(type);
        await _gateway.Join(room, "bob", "b1");
        int left = 0;
        script.Left = r => r.ToServer(Topic, $"left-{++left}");

        await _gateway.Detach(room, "b1");
        await Polling.Until(() => Volatile.Read(ref left) == 1, "bob's departure");
        await _gateway.Detach(room, "a1");
        await Polling.Until(() => Volatile.Read(ref left) == 2, "alice's departure");

        // The answer comes after the operation in which alice left.
        RoomReply join = await _gateway.Join(room, "alice", "a2", create: false);
        Assert.Equal(sends ? Wire.Codes.Joined : Wire.Codes.RoomNotFound, join.Code);
        Assert.Equal(sends ? ["left-1", "left-2"] : ["left-1"], listener.Events);
    }

    // ---------------------------------------------------------------- a listener that fails

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_process_that_cannot_be_reached_changes_nothing_for_the_command_the_members_or_the_others(bool throws)
    {
        (RoomAddress room, _, RecordingListener first) = await ListenedRoom("pscripted");
        RecordingListener second = await Listen(room, "p2", 1, Topic);
        RecordingListener third = await Listen(room, "p3", 1, Topic);
        first.Answer = second.Answer = () =>
            throws ? throw new InvalidOperationException("Gone.") : Task.FromException(new InvalidOperationException("Gone."));

        foreach (int change in (int[])[1, 2])
        {
            RoomReply reply = await Run(room, r =>
            {
                r.State.Changes++;
                r.ToServer(Topic, "changed", r.State.Changes);
                r.ToAll("told", r.State.Changes);
            });
            Assert.Equal(ReplyStatus.Ok, reply.Status);
            Assert.Equal(change, await Changes(room));
        }

        Assert.All((RecordingListener[])[first, second, third], listener => Assert.Equal(["changed:1", "changed:2"], listener.Events));
        List<Delivered> told = await _gateway.WaitFor("a1", events => events.Count(e => e.Type == "told") == 2);
        Assert.Equal(["1", "2"], told.Where(e => e.Type == "told").Select(e => e.Json));
    }

    [Fact]
    public async Task A_room_does_not_wait_for_a_process_that_does_not_answer()
    {
        (RoomAddress room, _, RecordingListener listener) = await ListenedRoom();
        TaskCompletionSource never = new();
        listener.Answer = () => never.Task;

        Assert.Equal(ReplyStatus.Ok, (await Run(room, r => r.ToServer(Topic, "one")).WaitAsync(s_limit)).Status);
        Assert.Equal(ReplyStatus.Ok, (await Run(room, r => r.ToServer(Topic, "two")).WaitAsync(s_limit)).Status);
        Assert.Equal(["one", "two"], listener.Events);
    }

    // ---------------------------------------------------------------- members

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task Members_get_the_same_with_and_without_events_for_the_server(string type)
    {
        (string Members, IReadOnlyList<string> Server) with = await Play(type, toServer: true);
        (string Members, IReadOnlyList<string> Server) without = await Play(type, toServer: false);

        Assert.Equal(without.Members, with.Members);
        Assert.Equal(["secret-1", "secret-2", "secret-1", "secret-2"], with.Server);

        // Everything the members got was sent in this room too, and none of it went to the process that listens.
        Assert.Empty(without.Server);
    }

    /// <summary>
    /// Plays the same in a new room and gives all that members and the dashboard see of it, without what is new for each
    /// room, and what the server got. The process that listens names every topic after an event that members get.
    /// </summary>
    private async Task<(string Members, IReadOnlyList<string> Server)> Play(string type, bool toServer)
    {
        FakeGateway gateway = new(fixture.Cluster.Client);
        RoomAddress room = Rooms.New(type);
        string incarnation = (await gateway.Join(room, "alice", "a1")).Incarnation!;
        await gateway.Join(room, "bob", "b1");
        RecordingListener listener = await Listen(room, "p1", 1, Topic);
        string[] others = ["told", "whispered", "kept", "alice", "bob"];
        for (int i = 0; i < others.Length; i++)
        {
            await Listen(room, "p1", i + 2, others[i]);
        }

        RoomScript.For(room.Id).Run = r =>
        {
            r.State.Changes++;
            Secret("secret-1");
            r.ToAll("told", r.State.Changes);
            r.ToOne("bob", "whispered");
            Secret("secret-2");
            r.ToAll("kept", r.State.Changes, keep: true);
            return Task.FromResult<object?>(r.State.Changes);

            void Secret(string name)
            {
                if (toServer)
                {
                    r.ToServer(Topic, name);
                }
            }
        };

        List<RoomReply> replies = [];
        replies.Add(await gateway.Command(room, "alice", "a1", "run", commandId: "c1"));
        await gateway.Detach(room, "b1");
        replies.Add(await gateway.Command(room, "alice", "a1", "run", commandId: "c2"));
        RoomReply rejoined = await gateway.Join(room, "bob", "b2", incarnation: incarnation, history: 1);
        RoomReply history = await gateway.History(room, "alice");
        string inspected = await Grain(room).Inspect();

        // The last thing each connection is sent, so that everything before it has arrived too.
        await gateway.Command(room, "alice", "a1", "run", commandId: "c1");
        RoomScript.For(room.Id).Run = r =>
        {
            r.ToAll("last");
            return Task.FromResult<object?>(null);
        };
        await gateway.Command(room, "alice", "a1", "run");
        await gateway.WaitFor("a1", events => events.Any(e => e.Type == "last") && IsWhole(events));
        await gateway.WaitFor("b2", events => events.Any(e => e.Type == "last"));
        await gateway.WaitFor("b1", events => events.Count(e => e.Type is "told" or "whispered" or "kept") == 3);

        StringBuilder seen = new();
        foreach (Delivered got in (Delivered[])[.. gateway.For("a1"), .. gateway.For("b1"), .. gateway.For("b2")])
        {
            seen.AppendLine($"{got.ClientId} {got.Type} seq {got.Seq} {got.Sequenced} history {got.History} {got.Json}");
        }

        foreach (RoomReply reply in replies)
        {
            seen.AppendLine($"{reply.Status} {reply.Code} {JsonSerializer.Serialize(reply.Data)}");
        }

        SnapshotData snapshot = rejoined.Snapshot!;
        seen.AppendLine($"at {snapshot.At} history {snapshot.History} gap {snapshot.Gap} {JsonSerializer.Serialize(snapshot.View)}");
        seen.AppendLine(JsonSerializer.Serialize(new { snapshot.Missed, snapshot.Members, history.Page }));
        seen.AppendLine(inspected);
        return (seen.ToString(), listener.Events);

        // Every sequence number from the first to the last is there.
        static bool IsWhole(List<Delivered> events)
        {
            List<long> seqs = [.. events.Where(e => e.Sequenced).Select(e => e.Seq).Order()];
            return seqs.Count == seqs[^1] - seqs[0] + 1;
        }
    }
}
