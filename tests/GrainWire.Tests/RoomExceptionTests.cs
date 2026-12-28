using System.Net.Sockets;
using System.Reflection;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Rules;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;

namespace GrainWire.Tests;

/// <summary>
/// The exceptions of GrainWire's rooms come out of a room's own grain method as what they are, also in another process, where
/// Orleans writes and reads them. The cluster's client is such a process to Orleans: its calls go over a connection.
/// </summary>
[Collection(ClusterCollection.Name)]
public class RoomExceptionTests(ClusterFixture fixture)
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private static readonly Exception[] s_exceptions =
    [
        new RoomEventsRefusedException("stale-room", "Another room."),
        new RoomNotCommittedException(),
        new RoomOutcomeUnknownException(),
        new RoomRejectedException("No."),
        new RoomRejectedException("Not your turn.", "not-your-turn"),
        new RoomRejectedException("Not JSON.", "bad-payload", new System.Text.Json.JsonException("'x' is no value.")),
        new RoomUnknownCommandException("fly"),
        new RulesServiceException("It answered 500."),
        new RulesServiceException("Not reached.", new HttpRequestException("Refused.", new SocketException(111))),
    ];

    private readonly FakeGateway _gateway = new(fixture.Cluster.Client);

    public static TheoryData<int> Exceptions => [.. Enumerable.Range(0, s_exceptions.Length)];

    private static IScriptedRoom Grain(IGrainFactory grains, RoomAddress room) => grains.GetGrain<IScriptedRoom>(room.ToGrainId());

    private async Task<(RoomAddress Room, RoomScript Script)> Created(string type)
    {
        RoomAddress room = Rooms.New(type);
        Assert.Equal(ReplyStatus.Ok, (await _gateway.Join(room, "alice", "a1")).Status);
        return (room, RoomScript.For(room.Id));
    }

    private async Task<int> Changes(RoomAddress room) =>
        FakeGateway.Read<int>((await _gateway.Command(room, "alice", "a1", "changes")).Data);

    /// <summary>What a program reads of an exception, and of those inside it.</summary>
    private static List<string> Read(Exception? exception)
    {
        List<string> read = [];
        for (; exception is not null; exception = exception.InnerException)
        {
            read.Add($"{exception.GetType().FullName}: {exception.Message}");
            read.AddRange(exception.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(property => property.PropertyType == typeof(string) && property.Name is not nameof(Exception.Message))
                .Select(property => $"{property.Name}={property.GetValue(exception)}"));
        }

        return read;
    }

    [Fact]
    public void Every_public_exception_that_a_room_can_throw_is_tested_here()
    {
        IEnumerable<Type> types = new[] { typeof(RoomRejectedException).Assembly, typeof(RulesServiceException).Assembly }
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(typeof(Exception).IsAssignableFrom);

        Assert.Equal(types.Select(type => type.Name).Order(), s_exceptions.Select(exception => exception.GetType().Name).Distinct().Order());
    }

    [Theory]
    [MemberData(nameof(Exceptions))]
    public async Task An_exception_of_a_rooms_own_grain_method_reaches_a_caller_in_another_process_as_what_it_is(int index)
    {
        Exception thrown = s_exceptions[index];
        (RoomAddress room, RoomScript script) = await Created("scripted");
        script.Run = _ => throw thrown;

        Exception? caught = await Record.ExceptionAsync(() => Grain(fixture.Cluster.Client, room).Change().WaitAsync(s_limit));

        Assert.NotSame(thrown, caught);
        Assert.Equal(Read(thrown), Read(caught));
    }

    [Fact]
    public async Task A_caller_in_another_process_is_told_that_a_change_could_not_be_saved()
    {
        (RoomAddress room, RoomScript script) = await Created("pscripted");
        script.Run = r => Task.FromResult<object?>(++r.State.Changes);
        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            await Assert.ThrowsAsync<RoomNotCommittedException>(() => Grain(fixture.Cluster.Client, room).Change().WaitAsync(s_limit));
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(0, await Changes(room));
    }

    public static TheoryData<bool, bool, bool, string> RejectionsOfOthers
    {
        get
        {
            TheoryData<bool, bool, bool, string> data = [];
            bool[] both = [true, false];
            foreach (bool sameSilo in both)
            {
                foreach (bool inOperation in both)
                {
                    foreach (bool unknownCommand in both)
                    {
                        data.Add(sameSilo, inOperation, unknownCommand, "pscripted-none");
                    }
                }
            }

            data.Add(true, false, false, "pscripted");
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(RejectionsOfOthers))]
    public async Task A_rejection_of_another_room_that_a_handler_lets_through_leaves_the_state_as_it_was_saved(
        bool sameSilo, bool inOperation, bool unknownCommand, string type)
    {
        (RoomAddress other, RoomScript otherScript) = await Created("scripted");
        otherScript.Run = _ => throw (unknownCommand ? new RoomUnknownCommandException("fly") : new RoomRejectedException("Full.", "full"));
        (RoomAddress room, RoomScript script) = await Created(type);
        IGrainFactory grains = sameSilo ? fixture.Cluster.GetSiloServiceProvider().GetRequiredService<IGrainFactory>() : fixture.Cluster.Client;
        script.Run = async r =>
        {
            r.State.Changes++;
            await (inOperation ? Grain(grains, other).Change() : Grain(grains, other).Check());
            return null;
        };

        RoomReply reply = await _gateway.Command(room, "alice", "a1", "run");

        Assert.Equal(unknownCommand ? "unknown-command" : "full", reply.Code);
        Assert.Equal(0, await Changes(room));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_room_without_rollback_trusts_a_rejection_that_its_own_code_made_after_a_wait(bool helper)
    {
        (RoomAddress room, RoomScript script) = await Created("pscripted-none");
        script.Run = async r =>
        {
            // Against the rule for such a room, so that it shows whether the room went back to its saved state.
            r.State.Changes++;
            await Task.Yield();
            if (helper)
            {
                throw new RoomRejectedException("No.");
            }

            r.Refuse();
            return null;
        };

        Assert.Equal(ReplyStatus.Rejected, (await _gateway.Command(room, "alice", "a1", "run")).Status);
        Assert.Equal(1, await Changes(room));
    }

    [Fact]
    public void An_inner_exception_that_Orleans_cannot_write_is_told_as_text_and_the_others_are_kept()
    {
        Serializer serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();
        LibraryException library = new("The circuit is open.", new TimeoutException("Too slow."));
        RulesServiceException thrown = new("Not reached.", new HttpRequestException("Refused.", library));
        string name = typeof(LibraryException).FullName!;   // not null for a type that is not generic

        Exception? read = serializer.Deserialize<Exception>(serializer.SerializeToArray<Exception>(thrown));

        Assert.Equal(
            [$"{typeof(RulesServiceException).FullName}: Not reached.", "System.Net.Http.HttpRequestException: Refused.",
                $"System.Exception: {name}: The circuit is open.", "System.TimeoutException: Too slow."],
            Chain(read));

        Assert.Same(library, thrown.InnerException!.InnerException);   // what was thrown is as it was
    }

    [Fact]
    public void Every_cause_of_an_aggregate_exception_is_kept_when_Orleans_cannot_write_one_of_them()
    {
        Serializer serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();
        AggregateException nested = new("Inside.", new IOException("third"), new LibraryException("fourth", new TimeoutException("deep")));
        AggregateException causes = new("Both.", new TimeoutException("first"), new LibraryException("second", new IOException("below")), nested);
        string name = typeof(LibraryException).FullName!;   // not null for a type that is not generic

        Exception? read = serializer.Deserialize<Exception>(serializer.SerializeToArray<Exception>(new RulesServiceException("Not reached.", causes)));

        AggregateException all = Assert.IsType<AggregateException>(Assert.IsType<RulesServiceException>(read).InnerException);
        Assert.Equal($"Both. (first) ({name}: second) (Inside. (third) ({name}: fourth))", all.Message);
        Assert.Equal(3, all.InnerExceptions.Count);
        Assert.Equal(["System.TimeoutException: first"], Chain(all.InnerExceptions[0]));
        Assert.Equal([$"System.Exception: {name}: second", "System.IO.IOException: below"], Chain(all.InnerExceptions[1]));
        AggregateException inside = Assert.IsType<AggregateException>(all.InnerExceptions[2]);
        Assert.Equal(["System.IO.IOException: third"], Chain(inside.InnerExceptions[0]));
        Assert.Equal([$"System.Exception: {name}: fourth", "System.TimeoutException: deep"], Chain(inside.InnerExceptions[1]));
    }

    private static List<string> Chain(Exception? exception)
    {
        List<string> chain = [];
        for (; exception is not null; exception = exception.InnerException)
        {
            chain.Add($"{exception.GetType().FullName}: {exception.Message}");
        }

        return chain;
    }

    private sealed class LibraryException(string message, Exception inner) : Exception(message, inner);
}
