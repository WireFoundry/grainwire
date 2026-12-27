using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Contracts;
using GrainWire.Tests.Support;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;

namespace GrainWire.Tests;

/// <summary>
/// The contract of a room's events for server code: what an app compiles against, what a room says until it can send
/// them, and what a room and a listening process will send each other.
/// </summary>
[Collection(ClusterCollection.Name)]
public class RoomEventContractTests(ClusterFixture fixture)
{
    // An assembly of its own, which sees only what is public.
    private const string Consumer = """
        public sealed class TaskState
        {
            public int Revision { get; set; }
        }

        public sealed record TaskChanged(int Revision, string? Preview);

        [RoomType("tasks")]
        public sealed class TaskRoom : RoomGrain<TaskState>
        {
            [OnMessage("progress")]
            public void Progress(PlayerId player, string preview)
            {
                State.Revision++;
                SendToServer("task-1", "task-changed", new TaskChanged(State.Revision, preview));
                SendToServer("task-1", "ping");
            }
        }

        public sealed class TaskStream(IRoomEvents events)
        {
            public async Task<bool> FollowAsync(
                RoomAddress room, string incarnation, Func<Task<int>> read, Action<TaskChanged> show, CancellationToken cancellationToken)
            {
                RoomEventsEnd? end;
                do
                {
                    try
                    {
                        await using RoomEventSubscription subscription =
                            await events.SubscribeAsync(room, incarnation, "task-1", cancellationToken);
                        int revision = await read();
                        await foreach (RoomServerEvent change in subscription.ReadAllAsync(cancellationToken))
                        {
                            if (change.Name == "task-changed" && change.Data.As<TaskChanged>() is { } news && news.Revision > revision)
                            {
                                revision = news.Revision;
                                show(news);
                            }
                        }

                        end = subscription.End;
                    }
                    catch (RoomEventsRefusedException refused) when (refused.Code is "room-not-found" or "stale-room")
                    {
                        return false;
                    }
                }
                while (end is RoomEventsEnd.Overflow or RoomEventsEnd.Interrupted);

                return end is RoomEventsEnd.RoomClosed;
            }
        }
        """;

    [Fact]
    public void A_room_and_a_reader_of_its_events_compile_against_the_public_types_alone()
    {
        Assert.Empty(ContractCompiler.Compile("Consumer", Consumer).GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public async Task A_command_that_sends_to_the_server_fails_and_changes_nothing_while_rooms_cannot_send_such_events()
    {
        FakeGateway gateway = new(fixture.Cluster.Client);
        RoomAddress room = Rooms.New("announcer");
        await gateway.Join(room, "alice", "a1");

        RoomReply reply = await gateway.Command(room, "alice", "a1", "announce", new AnnounceRequest("task-1", "changed"));

        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (reply.Status, reply.Code));
        RoomReply changes = await gateway.Command(room, "alice", "a1", "changes");
        Assert.Equal(0, FakeGateway.Read<int>(changes.Data));
    }

    [Theory]
    [InlineData("task-1", "changed", nameof(NotSupportedException))]
    [InlineData(null, "changed", "ArgumentException:topic")]
    [InlineData("", "changed", "ArgumentException:topic")]
    [InlineData("*", "changed", "ArgumentException:topic")]
    [InlineData("tasks/1", "changed", "ArgumentException:topic")]
    [InlineData("task-1\n", "changed", "ArgumentException:topic")]
    [InlineData("task-1", null, "ArgumentException:name")]
    [InlineData("task-1", "", "ArgumentException:name")]
    [InlineData("task-1", "$closed", "ArgumentException:name")]
    [InlineData("task-1", "changed\n", "ArgumentException:name")]
    public async Task A_topic_and_an_event_name_for_the_server_are_checked_and_no_topic_is_a_wildcard(
        string? topic, string? name, string expected)
    {
        FakeGateway gateway = new(fixture.Cluster.Client);
        RoomAddress room = Rooms.New("announcer");
        await gateway.Join(room, "alice", "a1");

        RoomReply reply = await gateway.Command(room, "alice", "a1", "try-announce", new AnnounceRequest(topic, name));

        Assert.Equal(expected, FakeGateway.Read<string>(reply.Data));
    }

    [Fact]
    public async Task A_topic_and_an_event_name_for_the_server_have_at_most_128_characters()
    {
        FakeGateway gateway = new(fixture.Cluster.Client);
        RoomAddress room = Rooms.New("announcer");
        await gateway.Join(room, "alice", "a1");
        string longest = new('x', 128);

        async Task<string> Try(string topic, string name) => FakeGateway.Read<string>(
            (await gateway.Command(room, "alice", "a1", "try-announce", new AnnounceRequest(topic, name))).Data);

        Assert.Equal(nameof(NotSupportedException), await Try(longest, longest));
        Assert.Equal("ArgumentException:topic", await Try(longest + "x", "changed"));
        Assert.Equal("ArgumentException:name", await Try("task-1", longest + "x"));
    }

    [Fact]
    public async Task A_room_sends_to_the_server_only_inside_an_operation()
    {
        IAnnouncerRoom room = fixture.Cluster.Client.GetGrain<IAnnouncerRoom>(Rooms.New("announcer").ToGrainId());

        Assert.Equal(nameof(InvalidOperationException), await room.AnnounceOutside());
    }

    [Fact]
    public void Nothing_registers_the_service_before_subscriptions_are_built()
    {
        Assert.Null(fixture.Cluster.Client.ServiceProvider.GetService<IRoomEvents>());
    }

    [Fact]
    public void A_batch_for_a_listening_process_reads_the_same_on_the_other_side()
    {
        Serializer serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();
        RoomEventBatch batch = new()
        {
            Room = new RoomAddress("tasks", "agent-1"),
            Incarnation = "i1",
            Items = [new() { Numbers = [1, 3], Name = "changed", Data = [1, 2] }, new() { Numbers = [2], Name = "ping" }],
        };
        RoomEventBatch notice = new() { Room = batch.Room, Incarnation = "i1", End = RoomEventsEnd.RoomClosed, Ended = [1, 2, 3] };

        RoomEventBatch read = serializer.Deserialize<RoomEventBatch>(serializer.SerializeToArray(batch))!;
        RoomEventBatch end = serializer.Deserialize<RoomEventBatch>(serializer.SerializeToArray(notice))!;

        Assert.Equal((batch.Room, "i1", null), (read.Room, read.Incarnation, read.End));
        Assert.Equal(["changed", "ping"], read.Items.Select(item => item.Name));
        Assert.Equal([1, 3], read.Items[0].Numbers);
        Assert.Equal([1, 2], read.Items[0].Data!);
        Assert.Equal([2], read.Items[1].Numbers);
        Assert.Null(read.Items[1].Data);
        Assert.Empty(end.Items);
        Assert.Equal(RoomEventsEnd.RoomClosed, end.End);
        Assert.Equal([1, 2, 3], end.Ended);
    }
}
