using GrainWire.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GrainWire;

/// <summary>
/// Extension methods that add GrainWire to an Orleans client.
/// </summary>
public static class GrainWireClientExtensions
{
    /// <summary>
    /// Registers what a host that is only an Orleans client needs: <see cref="IRoomCommands"/>, for server code that
    /// sends rooms commands, <see cref="IRoomEvents"/>, for server code that hears what rooms tell it, and the default
    /// <see cref="IRoomSerializer"/> unless one is registered. Call it in a standalone gateway and in any app that reaches
    /// the rooms through <c>UseOrleansClient</c>.
    /// </summary>
    /// <remarks>
    /// The serializer writes the payloads of the commands this host sends, and the room reads them with the silo's. It also
    /// reads the payloads of the events that rooms send to this host.
    /// An app that replaces the serializer on its silos registers the same one here, as a singleton
    /// <see cref="IRoomSerializer"/> in the host's services.
    /// </remarks>
    /// <param name="builder">The client builder to register GrainWire on.</param>
    /// <returns>The same <paramref name="builder"/>, for chaining.</returns>
    public static IClientBuilder AddGrainWireClient(this IClientBuilder builder)
    {
        builder.Services.TryAddSingleton<IRoomSerializer>(_ => new JsonRoomSerializer());
        builder.Services.TryAddSingleton<IRoomCommands, RoomCommands>();
        RoomEvents.Register(builder.Services);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILifecycleParticipant<IClusterClientLifecycle>, RoomEventsLifetime>());
        LogIds.Register(builder.Services);
        RoomExceptionCodec.Register(builder.Services);
        return builder;
    }
}
