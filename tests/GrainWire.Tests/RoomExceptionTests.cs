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

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_room_that_trusts_its_own_rejections_goes_back_to_its_saved_state_for_one_of_another_room(bool sameSilo, bool unknownCommand)
    {
        (RoomAddress other, RoomScript otherScript) = await Created("scripted");
        otherScript.Run = _ => throw (unknownCommand ? new RoomUnknownCommandException("fly") : new RoomRejectedException("Full.", "full"));
        (RoomAddress room, RoomScript script) = await Created("pscripted-none");
        IGrainFactory grains = sameSilo ? fixture.Cluster.GetSiloServiceProvider().GetRequiredService<IGrainFactory>() : fixture.Cluster.Client;
        script.Run = async r =>
        {
            r.State.Changes++;
            await Grain(grains, other).Change();
            return null;
        };

        RoomReply reply = await _gateway.Command(room, "alice", "a1", "run");

        Assert.Equal(unknownCommand ? "unknown-command" : "full", reply.Code);
        Assert.Equal(0, await Changes(room));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_rejection_that_was_sent_to_another_process_says_nothing_about_the_state_there(bool unknownCommand)
    {
        Exception failure = unknownCommand ? new RoomUnknownCommandException("fly") : new RoomRejectedException("Full.");
        Assert.True(CommandContext.ChangesNothing(failure));
        Serializer serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();

        Exception? read = serializer.Deserialize<Exception>(serializer.SerializeToArray(failure));

        Assert.IsType(failure.GetType(), read);
        Assert.False(CommandContext.ChangesNothing(read));
    }
}
